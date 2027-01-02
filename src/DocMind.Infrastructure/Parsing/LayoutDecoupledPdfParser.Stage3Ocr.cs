using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Ocr;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.Infrastructure.Parsing;

public sealed partial class LayoutDecoupledPdfParser
{
    private async Task<IReadOnlyList<ParsedSegment>[]> ExecuteStage3OcrAsync(
        string fileName,
        int totalPages,
        RuntimePolicy policy,
        string stage2Hash,
        string stage3Hash,
        PdfStageRunContext? stageCtx,
        IPdfStageStore? stageStore,
        PdfCheckpoints? checkpoints,
        Stage1PageArtifact[] stage1Artifacts,
        Stage2PageArtifact[] stage2Artifacts,
        Dictionary<string, byte[]>?[] inMemCrops,
        byte[]?[] inMemPreviews,
        Stage3PageArtifact[] stage3Artifacts,
        CancellationToken ct)
    {
        stageCtx?.Tracker.SetActive(IngestionStage.Ocr);
        if (stageCtx is not null) await stageCtx.ReportAsync(null, ct);

        var results = new IReadOnlyList<ParsedSegment>[totalPages];
        var statsLock = new object();
        var completedPages = new HashSet<int>();
        var routeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var reviewPages = new SortedSet<int>();
        long totalDetected = 0, totalNoise = 0, totalRegions = 0, totalCacheHits = 0, totalDupes = 0;

        void RecordStats(Stage3PageArtifact artifact)
        {
            lock (statsLock)
            {
                completedPages.Add(artifact.PageNumber);
                routeCounts[artifact.RouteName] = routeCounts.GetValueOrDefault(artifact.RouteName) + 1;
                if (artifact.NeedsReview) reviewPages.Add(artifact.PageNumber);
                totalDetected += artifact.Diagnostics.TotalDetected;
                totalNoise += artifact.Diagnostics.DiscardedNoiseCount;
                totalRegions += artifact.Diagnostics.KeptRegionCount;
                totalCacheHits += artifact.Diagnostics.CacheHits;
                totalDupes += artifact.Diagnostics.DuplicateCount;
            }
        }

        PageProgress SnapshotJobProgress()
        {
            lock (statsLock)
            {
                var summary = new PdfRouteSummary(new Dictionary<string, int>(routeCounts, StringComparer.Ordinal), [.. reviewPages]);
                var layout = new PdfLayoutStats(
                    (int)totalDetected, (int)totalNoise, (int)totalRegions, (int)totalCacheHits, (int)totalDupes);
                return new PageProgress(
                    completedPages.Count,
                    totalPages,
                    System.Text.Json.JsonSerializer.Serialize(summary),
                    System.Text.Json.JsonSerializer.Serialize(layout));
            }
        }

        var bypassOcrCache = stageCtx?.StartStage == IngestionStage.Ocr;

        await Parallel.ForEachAsync(Enumerable.Range(1, totalPages),
            new ParallelOptions { MaxDegreeOfParallelism = policy.OcrParallelism, CancellationToken = ct },
            async (page, token) =>
            {
                var stage2 = stage2Artifacts[page - 1];
                var activeDocId = OcrIngestionScope.CurrentDocumentId;
                var activeTenantId = OcrIngestionScope.CurrentTenantId;

                if (stageStore is not null && stageCtx is not null)
                {
                    var cachedStage3 = await stageStore.TryGetStage3PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, stage3Hash, page, token);
                    if (cachedStage3 is not null)
                    {
                        var cropMap = inMemCrops[page - 1] ?? await LoadStage2CropMapAsync(stageStore, stage2, token);
                        var previewBytes = inMemPreviews[page - 1]
                            ?? await stageStore.ReadObjectBytesAsync(stage2.PreviewObjectKey, stage2.PreviewSha256, token);
                        inMemCrops[page - 1] = null;
                        inMemPreviews[page - 1] = null;

                        if (activeDocId is Guid docId && activeTenantId is Guid tid)
                        {
                            await MirrorAttemptAssetsAsync(
                                tid, docId, page, stage2, cropMap, previewBytes, cachedStage3.Diagnostics, token);
                        }

                        var rehydrated = MaterializeSegments(cachedStage3, activeDocId);
                        results[page - 1] = rehydrated;
                        stage3Artifacts[page - 1] = cachedStage3;
                        RecordStats(cachedStage3);
                        stageCtx.Tracker.RecordPage(IngestionStage.Ocr, cached: true, 0);
                        await stageCtx.ReportAsync(SnapshotJobProgress(), token);
                        return;
                    }
                }

                if (checkpoints is not null && await checkpoints.RestoreAsync(page, policy.MaxOcrPagesPerFile, token) is { } restored)
                {
                    results[page - 1] = restored;
                    inMemCrops[page - 1] = null;
                    inMemPreviews[page - 1] = null;
                    return;
                }

                var crops = inMemCrops[page - 1]
                    ?? (stageStore is not null ? await LoadStage2CropMapAsync(stageStore, stage2, token) : throw new InvalidDataException($"Missing Stage 2 crops for page {page}."));
                var preview = inMemPreviews[page - 1]
                    ?? (stageStore is not null ? await stageStore.ReadObjectBytesAsync(stage2.PreviewObjectKey, stage2.PreviewSha256, token) : null);
                inMemCrops[page - 1] = null;
                inMemPreviews[page - 1] = null;

                var images = BuildOcrImageList(stage2, crops, activeDocId);
                if (activeDocId is Guid saveDocId && images.Count > 0)
                    await storage.SavePageImagesAsync(saveDocId, page, images, token);
                if (storage is ObjectOcrPageStorage objStorage && preview is not null)
                    await objStorage.SavePreviewAsync(page, preview, token);

                var inspectedRegions = stage2.KeptRegions.Select(r => new OcrInspectedRegion(
                    r.OrderIndex, r.RawIndex, r.RegionType, r.Left, r.Top, r.Right, r.Bottom, r.Bbox, r.Confidence,
                    r.OrderIndex / policy.MaxRegionsPerBatch, PromptTaskFor(r.RegionType), null, null,
                    false, 0, "Blocked", null, null, false, r.AssetName)).ToArray();
                var batchDiagnostics = new List<OcrBatchDiagnostic>();
                var stage3ByOrder = new Stage3SegmentData?[images.Count];
                var materialByOrder = new ParsedSegment?[images.Count];
                var cacheHits = 0;
                var cacheMisses = 0;
                var pageOutcome = "Ready";
                string? pageError = null;
                var ocrSw = Stopwatch.StartNew();

                try
                {
                    var taskBatches = OcrPageProcessor.BuildTaskGroupedBatches(
                        images, policy.MaxRegionsPerBatch, OcrPageProcessor.MaxImageBytes);
                    for (var batchIndex = 0; batchIndex < taskBatches.Count; batchIndex++)
                    {
                        var batch = taskBatches[batchIndex];
                        var batchImages = batch.Select(item => item.Image).ToArray();
                        var orderIndices = batch.Select(item => item.OrderIndex).ToArray();
                        var telemetry = new OcrBatchTelemetry(batch.Count);
                        try
                        {
                            IReadOnlyList<OcrResult> extracted;
                            using (OcrIngestionScope.BeginBatchTelemetry(telemetry))
                                extracted = await OcrPageProcessor.ExtractAsync(ocr, batchImages, page, $"{fileName}, page {page}", token, bypassOcrCache);
                            if (extracted.Count != batch.Count)
                                throw new InvalidDataException("OCR returned an incomplete region batch.");

                            var batchHits = 0;
                            var batchMisses = 0;
                            var batchOutcome = "Pass";
                            string? batchErr = null;
                            for (var i = 0; i < batch.Count; i++)
                            {
                                var orderIdx = batch[i].OrderIndex;
                                var rawResult = extracted[i];
                                var regTel = telemetry.Regions[i];
                                var cacheHit = regTel?.CacheHit ?? rawResult.CacheHit;
                                if (cacheHit) { cacheHits++; batchHits++; }
                                else { cacheMisses++; batchMisses++; }

                                var meta = batch[i].Image.SourceMeta!;
                                var result = OcrQualityValidator.Assess(rawResult, meta.RegionType, policy.NeedsReviewThreshold);
                                var indexText = OcrQualityValidator.IndexText(result);
                                var regionOutcome = regTel?.Outcome ?? (string.IsNullOrWhiteSpace(result.MarkdownText) ? "Empty" : "Pass");
                                if (regionOutcome == "Unstructured") { batchOutcome = "Unstructured"; batchErr ??= regTel?.ErrorMessage ?? result.Warning; }
                                var needsReview = result.ForceNeedsReview;
                                var valWarning = result.ValidationWarning ?? regTel?.ValidationWarning;
                                inspectedRegions[orderIdx] = inspectedRegions[orderIdx] with
                                {
                                    BatchIndex = batchIndex,
                                    PromptTask = regTel?.PromptTask ?? inspectedRegions[orderIdx].PromptTask,
                                    PromptVersion = regTel?.PromptVersion,
                                    PromptHash = regTel?.PromptHash,
                                    CacheHit = cacheHit,
                                    Attempts = regTel?.Attempts ?? (cacheHit ? 0 : 1),
                                    Outcome = regionOutcome,
                                    ErrorMessage = regTel?.ErrorMessage ?? result.Warning,
                                    MarkdownText = result.MarkdownText,
                                    NeedsReview = needsReview,
                                    Confidence = Math.Round(inspectedRegions[orderIdx].Confidence, 4),
                                    ValidationWarning = valWarning,
                                    Escalated = regTel?.Escalated ?? false,
                                    EscalationReason = regTel?.EscalationReason,
                                    EscalatedModel = regTel?.EscalatedModel
                                };

                                if (string.IsNullOrWhiteSpace(result.MarkdownText)) continue;
                                var kept = stage2.KeptRegions[orderIdx];
                                var sectionTitle = meta.FigureIndex.HasValue
                                    ? $"Page {page} — Figure {meta.FigureIndex}"
                                    : $"Page {page} — {meta.RegionType}";
                                stage3ByOrder[orderIdx] = new Stage3SegmentData(
                                    indexText, page, sectionTitle, true, result.Confidence, needsReview,
                                    meta with { FigureUrl = null }, null, kept.AssetName);
                                materialByOrder[orderIdx] = new ParsedSegment(
                                    indexText, page, sectionTitle, true, result.Confidence, needsReview, meta);
                            }
                            batchDiagnostics.Add(new OcrBatchDiagnostic(batchIndex, Math.Max(telemetry.Attempts, batchHits == batch.Count ? 0 : 1),
                                batchOutcome, batchHits, batchMisses, orderIndices, batchErr));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                        {
                            pageOutcome = "Failed";
                            pageError = SafePageError(ex);
                            for (var i = 0; i < batch.Count; i++)
                            {
                                var regTel = telemetry.Regions[i];
                                var orderIdx = batch[i].OrderIndex;
                                inspectedRegions[orderIdx] = inspectedRegions[orderIdx] with
                                {
                                    BatchIndex = batchIndex,
                                    PromptTask = regTel?.PromptTask ?? inspectedRegions[orderIdx].PromptTask,
                                    PromptVersion = regTel?.PromptVersion,
                                    PromptHash = regTel?.PromptHash,
                                    CacheHit = regTel?.CacheHit ?? false,
                                    Attempts = Math.Max(regTel?.Attempts ?? 0, Math.Max(telemetry.Attempts, 1)),
                                    Outcome = "Failed",
                                    ErrorMessage = regTel?.ErrorMessage ?? pageError
                                };
                            }
                            batchDiagnostics.Add(new OcrBatchDiagnostic(batchIndex, Math.Max(telemetry.Attempts, 1),
                                "Failed", 0, batch.Count, orderIndices, telemetry.BatchError ?? pageError));
                            throw;
                        }
                    }
                }
                finally
                {
                    ocrSw.Stop();
                    if (diagnostics is not null && activeDocId is Guid dDocId && activeTenantId is Guid dTid && !token.IsCancellationRequested)
                    {
                        var renderMs = stage1Artifacts[page - 1]?.RenderDurationMs ?? 0;
                        var pageDiag = new OcrPageDiagnostics(
                            page, stage2.ImageWidthPx, stage2.ImageHeightPx, "LayoutDecoupledVision",
                            Path.GetFileName(policy.LayoutModelPath), policy.CropPaddingPx, policy.MaxRegionsPerBatch,
                            stage2.RawDetections.Count, stage2.DiscardedNoiseCount, stage2.DuplicateCount, stage2.KeptRegions.Count,
                            cacheHits, cacheMisses, pageOutcome, pageError,
                            new OcrPipelineTimings(renderMs, stage2.OnnxMs, stage2.XyCutMs, stage2.CropMs, ocrSw.ElapsedMilliseconds),
                            stage2.RawDetections, inspectedRegions, batchDiagnostics, DateTimeOffset.UtcNow, policy.RenderScalePx);
                        await diagnostics.SavePageDiagnosticsAsync(dTid, dDocId, pageDiag, preview, CancellationToken.None);
                    }
                }

                var stage3Segments = stage3ByOrder.OfType<Stage3SegmentData>().ToList();
                var materialSegments = materialByOrder.OfType<ParsedSegment>().ToList();

                var extractedCodes = visualCodeDecoder is not null && preview is { Length: > 0 }
                    ? visualCodeDecoder.Decode(preview)
                    : [];
                if (extractedCodes.Count > 0)
                {
                    var combinedPageText = string.Join('\n', materialSegments.Select(s => s.Text));
                    var missingCodes = VisualCodeEnrichment.FilterMissing(combinedPageText, extractedCodes);
                    if (VisualCodeEnrichment.FormatBlock(missingCodes) is { } codeBlock)
                    {
                        var codeMeta = new DocumentSourceMeta(
                            Page: page, Bbox: null, ExtractionMethod: "VisualCodeDecoder", RegionType: "visual_code");
                        stage3Segments.Add(new Stage3SegmentData(
                            codeBlock, page, $"Page {page} — Visual Codes", true, 1.0, false, codeMeta, null, null));
                        materialSegments.Add(new ParsedSegment(
                            codeBlock, page, $"Page {page} — Visual Codes", true, 1.0, false, codeMeta, null));
                    }
                }

                var completedDiag = new OcrPageDiagnostics(
                    page, stage2.ImageWidthPx, stage2.ImageHeightPx, "LayoutDecoupledVision",
                    Path.GetFileName(policy.LayoutModelPath), policy.CropPaddingPx, policy.MaxRegionsPerBatch,
                    stage2.RawDetections.Count, stage2.DiscardedNoiseCount, stage2.DuplicateCount, stage2.KeptRegions.Count,
                    cacheHits, cacheMisses, pageOutcome, pageError,
                    new OcrPipelineTimings(stage1Artifacts[page - 1]?.RenderDurationMs ?? 0, stage2.OnnxMs, stage2.XyCutMs, stage2.CropMs, ocrSw.ElapsedMilliseconds),
                    stage2.RawDetections, inspectedRegions, batchDiagnostics, DateTimeOffset.UtcNow, policy.RenderScalePx,
                    extractedCodes.Count > 0 ? extractedCodes : null);
                if (extractedCodes.Count > 0 && diagnostics is not null && activeDocId is Guid okDocId && activeTenantId is Guid okTid && !token.IsCancellationRequested)
                    await diagnostics.SavePageDiagnosticsAsync(okTid, okDocId, completedDiag, preview, CancellationToken.None);
                var pageArtifact = new Stage3PageArtifact(
                    page, "LayoutDecoupledVision",
                    stage3Segments.Count == 0 || stage3Segments.Any(s => s.NeedsReview),
                    ocrSw.ElapsedMilliseconds, stage3Segments, completedDiag);

                stage3Artifacts[page - 1] = pageArtifact;
                results[page - 1] = materialSegments;
                RecordStats(pageArtifact);

                if (stageStore is not null && stageCtx is not null)
                {
                    await stageStore.SaveStage3PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, stage3Hash, pageArtifact, token);
                    stageCtx.Tracker.RecordPage(IngestionStage.Ocr, cached: false, ocrSw.ElapsedMilliseconds);
                    await stageCtx.ReportAsync(SnapshotJobProgress(), token);
                }

                if (checkpoints is not null)
                {
                    await checkpoints.SaveAsync(page, "LayoutDecoupledVision", materialSegments, token,
                        new PdfLayoutStats(stage2.RawDetections.Count, stage2.DiscardedNoiseCount, stage2.KeptRegions.Count, cacheHits, stage2.DuplicateCount));
                }
            });

        return results;
    }

    private async Task MirrorAttemptAssetsAsync(
        Guid tenantId,
        Guid documentId,
        int page,
        Stage2PageArtifact stage2,
        IReadOnlyDictionary<string, byte[]> cropBytes,
        byte[]? previewBytes,
        OcrPageDiagnostics diag,
        CancellationToken ct)
    {
        var images = BuildOcrImageList(stage2, cropBytes, documentId);
        if (images.Count > 0)
            await storage.SavePageImagesAsync(documentId, page, images, ct);
        if (storage is ObjectOcrPageStorage objStorage && previewBytes is not null)
            await objStorage.SavePreviewAsync(page, previewBytes, ct);
        if (diagnostics is not null)
            await diagnostics.SavePageDiagnosticsAsync(tenantId, documentId, diag, previewBytes, ct);
    }

    private static List<OcrPageImageData> BuildOcrImageList(
        Stage2PageArtifact stage2,
        IReadOnlyDictionary<string, byte[]> cropBytes,
        Guid? activeDocId)
    {
        var images = new List<OcrPageImageData>(stage2.KeptRegions.Count);
        foreach (var kept in stage2.KeptRegions)
        {
            if (!cropBytes.TryGetValue(kept.AssetName, out var bytes))
                throw new InvalidDataException($"Missing crop bytes '{kept.AssetName}' for page {stage2.PageNumber}.");
            var url = activeDocId is Guid doc && kept.FigureIndex.HasValue
                ? $"/api/documents/{doc:D}/assets/{kept.AssetName}"
                : null;
            images.Add(new OcrPageImageData(bytes, "image/png", new DocumentSourceMeta(
                Page: stage2.PageNumber, Bbox: kept.Bbox, FigureIndex: kept.FigureIndex, FigureUrl: url,
                ExtractionMethod: "LayoutDecoupledVision", RegionType: kept.RegionType)));
        }
        return images;
    }

    private static ParsedSegment[] MaterializeSegments(Stage3PageArtifact pageArtifact, Guid? activeDocId)
        => pageArtifact.Segments.Select(s =>
        {
            var meta = s.SourceMeta;
            if (meta is not null)
            {
                var url = activeDocId is Guid doc && meta.FigureIndex.HasValue && !string.IsNullOrWhiteSpace(s.AssetName)
                    ? $"/api/documents/{doc:D}/assets/{s.AssetName}"
                    : null;
                meta = meta with { FigureUrl = url };
            }
            return new ParsedSegment(s.Text, s.PageNumber, s.SectionTitle, s.IsOcr, s.OcrConfidence, s.NeedsReview, meta, s.TreePath);
        }).ToArray();

    private static async Task<Dictionary<string, byte[]>> LoadStage2CropMapAsync(
        IPdfStageStore stageStore,
        Stage2PageArtifact stage2,
        CancellationToken ct)
    {
        var map = new Dictionary<string, byte[]>(stage2.KeptRegions.Count, StringComparer.Ordinal);
        foreach (var region in stage2.KeptRegions)
        {
            var bytes = await stageStore.ReadObjectBytesAsync(region.CropObjectKey, region.CropSha256, ct)
                ?? throw new InvalidDataException($"Stage 2 crop '{region.AssetName}' failed verification for page {stage2.PageNumber}.");
            map[region.AssetName] = bytes;
        }
        return map;
    }

    private static async Task<string> ComputeStage3HashAsync(
        RuntimePolicy policy,
        string stage2Hash,
        PromptSession? prompts,
        CancellationToken ct)
    {
        var promptParts = new List<string>(OcrPromptTasks.Length);
        if (prompts is not null)
        {
            foreach (var task in OcrPromptTasks)
            {
                try
                {
                    var version = await prompts.PinAsync(task, ct);
                    promptParts.Add(FormattableString.Invariant($"{task}:{version.Version}:{version.Hash}"));
                }
                catch (PromptUnavailableException)
                {
                    promptParts.Add(task + ":missing");
                }
            }
        }

        var promptSig = string.Join(';', promptParts);
        var payload = FormattableString.Invariant(
            $"s3|v3|{stage2Hash}|{policy.AiProvider}|{policy.AiChatModel}|{policy.AiBaseUrl}|{policy.OcrEscalationProvider}|{policy.OcrEscalationModel}|{OcrQualityValidator.ValidatorVersion}|{policy.MaxRegionsPerBatch}|{policy.NeedsReviewThreshold:R}|{policy.MaxOcrPagesPerFile}|{promptSig}");
        return HashPrefix32(payload);
    }

    private static string PromptTaskFor(string regionType)
        => OcrPageProcessor.PromptTaskFor(regionType);

    private static string SafePageError(Exception ex) => ex switch
    {
        TimeoutException => "Vision OCR call timed out.",
        OcrQuotaExceededException => "OCR page quota exceeded.",
        InvalidDataException => ex.Message.Length > 200 ? ex.Message[..200] : ex.Message,
        _ => $"{ex.GetType().Name}: OCR processing failed."
    };
}
