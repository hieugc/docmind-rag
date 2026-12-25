using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Ocr;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SkiaSharp;
using UglyToad.PdfPig;

namespace DocMind.Infrastructure.Parsing;

public sealed class LayoutDecoupledPdfParser(ILayoutDetector detector, IOcrService ocr,
    IPdfPageRenderer renderer, PdfEngineReadiness readiness, IOcrPageStorage storage,
    IOptions<IngestionOptions> options, IOcrPageDiagnosticsStore? diagnostics = null,
    ISystemSettingsProvider? settingsProvider = null, IOptions<AiOptions>? aiOptions = null,
    IServiceScopeFactory? scopeFactory = null) : IStageAwarePdfParser
{
    private static readonly ConcurrentDictionary<(string Path, long Length, long LastWriteTicks), string> ModelHashCache = new();
    private static readonly string[] OcrPromptTasks =
        ["ocr.vision", "ocr.vision.text", "ocr.vision.table", "ocr.vision.formula", "ocr.vision.figure"];

    public bool CanParse(string fileName, string contentType) =>
        Path.GetExtension(fileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
        || contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);

    public async Task<string> ComputeStage3ConfigHashAsync(PromptSession? prompts, CancellationToken ct = default)
    {
        var policy = await ResolveRuntimePolicyAsync(ct);
        var stage2Hash = ComputeStage2ConfigHash(policy);
        return await ComputeStage3HashAsync(policy, stage2Hash, prompts, ct);
    }

    public async Task<IReadOnlyList<ParsedSegment>> HydrateReusedStage3Async(
        IPdfStageStore stageStore,
        Guid tenantId,
        Guid documentId,
        string contentHash,
        Stage3SegmentsManifest manifest,
        CancellationToken ct = default)
    {
        var allSegments = new List<ParsedSegment>();
        foreach (var pageArtifact in manifest.Pages.OrderBy(p => p.PageNumber))
        {
            ct.ThrowIfCancellationRequested();
            var stage2 = await stageStore.TryGetStage2PageAsync(
                tenantId, contentHash, manifest.Stage2ConfigHash, pageArtifact.PageNumber, ct)
                ?? throw new InvalidDataException($"Stage 2 layout cache incomplete for page {pageArtifact.PageNumber}.");

            var cropBytes = await LoadStage2CropMapAsync(stageStore, stage2, ct);
            var previewBytes = await stageStore.ReadObjectBytesAsync(stage2.PreviewObjectKey, stage2.PreviewSha256, ct);
            await MirrorAttemptAssetsAsync(
                tenantId, documentId, pageArtifact.PageNumber, stage2, cropBytes, previewBytes, pageArtifact.Diagnostics, ct);
            allSegments.AddRange(MaterializeSegments(pageArtifact, documentId));
        }

        return allSegments;
    }

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        if (readiness.UnavailableReason is { } reason) throw new InvalidOperationException("OCR_ENGINE_UNAVAILABLE: " + reason);
        var policy = await ResolveRuntimePolicyAsync(ct);
        var work = Directory.CreateTempSubdirectory("docmind-layout-pdf-");
        try
        {
            var source = Path.Combine(work.FullName, "input.pdf");
            await using (var output = File.Create(source)) await content.CopyToAsync(output, ct);
            using var pdf = PdfDocument.Open(source);
            var originalTotalPages = pdf.NumberOfPages;
            var maxPagesAllowed = policy.MaxOcrPagesPerFile;
            if (maxPagesAllowed <= 0)
                OcrIngestionScope.CheckFileAllowance(0);

            OcrIngestionScope.MarkLayoutPipeline();
            var totalPages = Math.Min(originalTotalPages, maxPagesAllowed);
            OcrIngestionScope.RecordPageBounds(originalTotalPages, totalPages);
            // PdfPig is used only for geometry, never embedded text extraction.
            var geometry = Enumerable.Range(1, totalPages).Select(n =>
            {
                var page = pdf.GetPage(n);
                var box = page.CropBox.Bounds;
                return new PageGeometry(box.Left, box.Bottom, box.Width, box.Height, page.Rotation.Value);
            }).ToArray();

            var stageCtx = OcrIngestionScope.StageContext;
            var stageStore = stageCtx?.StageStore;
            stageCtx?.Tracker.InitializeTotalPages(totalPages);

            var checkpoints = stageStore is null ? OcrIngestionScope.Checkpoints : null;
            if (checkpoints is not null)
            {
                var policyPrompt = OcrIngestionScope.Prompts is { } p ? await p.PinAsync("ocr.vision", ct) : null;
                await checkpoints.StartAsync(totalPages, new
                {
                    Pipeline = "LayoutDecoupledVision",
                    policy.LayoutModelPath,
                    policy.CropPaddingPx,
                    policy.MaxRegionsPerBatch,
                    policyPrompt?.Version,
                    policyPrompt?.Hash
                }, ct);
            }

            var stage2Hash = ComputeStage2ConfigHash(policy);
            var stage3Hash = await ComputeStage3HashAsync(policy, stage2Hash, OcrIngestionScope.Prompts, ct);
            if (stageCtx is not null)
                stageCtx.ResolvedStage3ConfigHash = stage3Hash;

            // Stage 1: Poppler Page Rendering
            var stage1Artifacts = new Stage1PageArtifact[totalPages];
            var stage1Pngs = new byte[]?[totalPages];
            await ExecuteStage1RenderAsync(
                source, work.FullName, geometry, policy, stageCtx, stageStore, stage1Artifacts, stage1Pngs, ct);

            // Stage 2: ONNX Layout Detection + XyCut Ordering + Crop Extraction
            var stage2Artifacts = new Stage2PageArtifact[totalPages];
            var inMemCrops = new Dictionary<string, byte[]>?[totalPages];
            var inMemPreviews = new byte[]?[totalPages];
            await ExecuteStage2LayoutAsync(
                source, work.FullName, geometry, policy, stage2Hash, stageCtx, stageStore, stage1Artifacts, stage1Pngs,
                stage2Artifacts, inMemCrops, inMemPreviews, ct);

            // Stage 3: Bounded Vision OCR + Telemetry + Inspection Assets
            var stage3Artifacts = new Stage3PageArtifact[totalPages];
            var results = await ExecuteStage3OcrAsync(
                fileName, totalPages, policy, stage2Hash, stage3Hash, stageCtx, stageStore, checkpoints,
                stage1Artifacts, stage2Artifacts, inMemCrops, inMemPreviews, stage3Artifacts, ct);

            if (stageStore is not null && stageCtx is not null)
            {
                var manifest = new Stage3SegmentsManifest(
                    totalPages, stage2Hash, stage3Hash, DateTimeOffset.UtcNow, stage3Artifacts,
                    originalTotalPages, totalPages);
                await stageStore.SaveStage3ManifestAsync(stageCtx.TenantId, stageCtx.ContentHash, stage3Hash, manifest, ct);
            }

            return results.SelectMany(r => r).ToArray();
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private async Task ExecuteStage1RenderAsync(
        string pdfPath,
        string workDir,
        PageGeometry[] geometry,
        RuntimePolicy policy,
        PdfStageRunContext? stageCtx,
        IPdfStageStore? stageStore,
        Stage1PageArtifact[] artifacts,
        byte[]?[] pngCache,
        CancellationToken ct)
    {
        var totalPages = geometry.Length;
        stageCtx?.Tracker.SetActive(IngestionStage.Render);
        if (stageCtx is not null) await stageCtx.ReportAsync(null, ct);

        await Parallel.ForEachAsync(Enumerable.Range(1, totalPages),
            new ParallelOptions { MaxDegreeOfParallelism = policy.PopplerConcurrency, CancellationToken = ct },
            async (page, token) =>
            {
                if (stageStore is not null && stageCtx is not null)
                {
                    var cached = await stageStore.TryGetStage1PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, policy.RenderScalePx, page, token);
                    if (cached is not null)
                    {
                        artifacts[page - 1] = cached;
                        stageCtx.Tracker.RecordPage(IngestionStage.Render, cached: true, 0);
                        await stageCtx.ReportAsync(null, token);
                        return;
                    }
                }

                var sw = Stopwatch.StartNew();
                var png = await renderer.RenderPageAsync(workDir, pdfPath, page, token);
                sw.Stop();
                var imgInfo = SKBitmap.DecodeBounds(png.Bytes);
                if (imgInfo.Width <= 0 || imgInfo.Height <= 0)
                    throw new InvalidDataException("Invalid rendered page.");

                var geom = geometry[page - 1];
                var artifact = new Stage1PageArtifact(
                    page, geom.Width, geom.Height, geom.Left, geom.Bottom, imgInfo.Width, imgInfo.Height,
                    string.Empty, string.Empty, png.Bytes.LongLength, sw.ElapsedMilliseconds);

                if (stageStore is not null && stageCtx is not null)
                {
                    await stageStore.SaveStage1PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, policy.RenderScalePx, artifact, png.Bytes, token);
                    artifact = await stageStore.TryGetStage1PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, policy.RenderScalePx, page, token) ?? artifact;
                }

                artifacts[page - 1] = artifact;
                pngCache[page - 1] = png.Bytes;
                if (stageCtx is not null)
                {
                    stageCtx.Tracker.RecordPage(IngestionStage.Render, cached: false, sw.ElapsedMilliseconds);
                    await stageCtx.ReportAsync(null, token);
                }
            });
    }

    private async Task ExecuteStage2LayoutAsync(
        string pdfPath,
        string workDir,
        PageGeometry[] geometry,
        RuntimePolicy policy,
        string stage2Hash,
        PdfStageRunContext? stageCtx,
        IPdfStageStore? stageStore,
        Stage1PageArtifact[] stage1Artifacts,
        byte[]?[] stage1Pngs,
        Stage2PageArtifact[] artifacts,
        Dictionary<string, byte[]>?[] inMemCrops,
        byte[]?[] inMemPreviews,
        CancellationToken ct)
    {
        var totalPages = geometry.Length;
        stageCtx?.Tracker.SetActive(IngestionStage.Layout);
        if (stageCtx is not null) await stageCtx.ReportAsync(null, ct);

        await Parallel.ForEachAsync(Enumerable.Range(1, totalPages),
            new ParallelOptions { MaxDegreeOfParallelism = policy.OcrParallelism, CancellationToken = ct },
            async (page, token) =>
            {
                if (stageStore is not null && stageCtx is not null)
                {
                    var cached = await stageStore.TryGetStage2PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, stage2Hash, page, token);
                    if (cached is not null)
                    {
                        artifacts[page - 1] = cached;
                        stage1Pngs[page - 1] = null;
                        stageCtx.Tracker.RecordPage(IngestionStage.Layout, cached: true, 0);
                        await stageCtx.ReportAsync(null, token);
                        return;
                    }
                }

                var pagePng = stage1Pngs[page - 1];
                if (pagePng is null && stageStore is not null)
                    pagePng = await stageStore.OpenStage1ImageAsync(stage1Artifacts[page - 1], token);
                if (pagePng is null)
                    throw new InvalidDataException($"Stage 1 rendered image missing for page {page}.");
                stage1Pngs[page - 1] = null; // Release Stage 1 buffer once Stage 2 picks it up.

                using var image = SKBitmap.Decode(pagePng) ?? throw new InvalidDataException("Invalid rendered page.");

                var onnxSw = Stopwatch.StartNew();
                var detected = detector is IRawLayoutDetector rawDetector
                    ? await rawDetector.DetectAllAsync(pagePng, token)
                    : await detector.DetectAsync(pagePng, token);
                var onnxMs = onnxSw.ElapsedMilliseconds;

                var xySw = Stopwatch.StartNew();
                var discardedNoise = detected.Count(r => r.IsNoise);
                var nonNoise = detected.Where(r => !r.IsNoise).ToArray();
                var deduped = nonNoise.Distinct().ToArray();
                var duplicateCount = nonNoise.Length - deduped.Length;
                var regions = XyCutReadingOrder.Sort(deduped);
                var xyCutMs = xySw.ElapsedMilliseconds;
                if (regions.Count > policy.MaxRegionsPerPage)
                    throw new InvalidDataException("Layout page exceeds region budget.");

                var orderByRegion = new Dictionary<LayoutRegion, int>(regions.Count);
                for (var idx = 0; idx < regions.Count; idx++) orderByRegion[regions[idx]] = idx;
                var rawIndexByRegion = new Dictionary<LayoutRegion, int>(deduped.Length);
                var seenDedup = new HashSet<LayoutRegion>();
                var rawDetections = new List<OcrRawDetection>(detected.Count);
                for (var rawIdx = 0; rawIdx < detected.Count; rawIdx++)
                {
                    var r = detected[rawIdx];
                    var isNoise = r.IsNoise;
                    var isDuplicate = !isNoise && !seenDedup.Add(r);
                    if (!isNoise && !isDuplicate) rawIndexByRegion[r] = rawIdx;
                    int? keptOrder = !isNoise && !isDuplicate && orderByRegion.TryGetValue(r, out var ord) ? ord : null;
                    rawDetections.Add(new OcrRawDetection(rawIdx, r.RegionType, r.Left, r.Top, r.Right, r.Bottom,
                        r.Confidence, isNoise, isDuplicate, keptOrder));
                }

                var cropSw = Stopwatch.StartNew();
                var keptRegions = new List<Stage2KeptRegion>(regions.Count);
                var cropPayloads = new List<(string AssetName, byte[] CropPng)>(regions.Count);
                var cropMap = new Dictionary<string, byte[]>(regions.Count, StringComparer.Ordinal);
                var geom = geometry[page - 1];
                var figure = 0;
                for (var rIdx = 0; rIdx < regions.Count; rIdx++)
                {
                    var region = regions[rIdx];
                    var left = Math.Clamp((int)Math.Floor(region.Left) - policy.CropPaddingPx, 0, image.Width);
                    var top = Math.Clamp((int)Math.Floor(region.Top) - policy.CropPaddingPx, 0, image.Height);
                    var right = Math.Clamp((int)Math.Ceiling(region.Right) + policy.CropPaddingPx, 0, image.Width);
                    var bottom = Math.Clamp((int)Math.Ceiling(region.Bottom) + policy.CropPaddingPx, 0, image.Height);
                    if (right <= left || bottom <= top) throw new InvalidDataException("Invalid layout crop.");
                    using var crop = new SKBitmap(right - left, bottom - top);
                    if (!image.ExtractSubset(crop, new SKRectI(left, top, right, bottom)))
                        throw new InvalidDataException("Cannot crop layout region.");
                    using var encoded = crop.Encode(SKEncodedImageFormat.Png, 100);
                    var cropBytes = encoded.ToArray();
                    if (policy.HighDpiRegionScalePx > policy.RenderScalePx
                        && region.RegionType is "table" or "isolate_formula"
                        && File.Exists(pdfPath))
                    {
                        cropBytes = await TryRenderHighDpiCropAsync(
                            pdfPath, workDir, page, image.Width, image.Height, region, policy, cropBytes, token);
                    }
                    var bbox = PdfBox(region, image.Width, image.Height, geom.Left, geom.Bottom, geom.Width, geom.Height, geom.Rotation);
                    var figIndex = region.RegionType is "figure" or "table" ? ++figure : (int?)null;
                    var assetName = ObjectOcrPageStorage.AssetName(page, rIdx, "image/png");
                    var rawIdx = rawIndexByRegion.GetValueOrDefault(region, rIdx);
                    keptRegions.Add(new Stage2KeptRegion(
                        rIdx, rawIdx, region.RegionType, region.Left, region.Top, region.Right, region.Bottom,
                        bbox, region.Confidence, figIndex, assetName, string.Empty, string.Empty, cropBytes.LongLength));
                    cropPayloads.Add((assetName, cropBytes));
                    cropMap[assetName] = cropBytes;
                }
                var cropMs = cropSw.ElapsedMilliseconds;

                var artifact = new Stage2PageArtifact(
                    page, image.Width, image.Height, discardedNoise, duplicateCount, onnxMs, xyCutMs, cropMs,
                    string.Empty, string.Empty, pagePng.LongLength, rawDetections, keptRegions);

                if (stageStore is not null && stageCtx is not null)
                {
                    await stageStore.SaveStage2PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, stage2Hash, artifact, pagePng, cropPayloads, token);
                    artifact = await stageStore.TryGetStage2PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, stage2Hash, page, token) ?? artifact;
                }

                artifacts[page - 1] = artifact;
                inMemCrops[page - 1] = cropMap;
                inMemPreviews[page - 1] = pagePng;
                if (stageCtx is not null)
                {
                    stageCtx.Tracker.RecordPage(IngestionStage.Layout, cached: false, onnxMs + xyCutMs + cropMs);
                    await stageCtx.ReportAsync(null, token);
                }
            });
    }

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
                                var validation = OcrQualityValidator.Validate(
                                    rawResult.MarkdownText, meta.RegionType, rawResult.Confidence, policy.NeedsReviewThreshold);
                                var result = validation.IsValid
                                    ? rawResult
                                    : rawResult with { Confidence = validation.AdjustedConfidence, Warning = rawResult.Warning ?? validation.FailureReason };

                                var regionOutcome = regTel?.Outcome ?? (string.IsNullOrWhiteSpace(result.MarkdownText) ? "Empty" : "Pass");
                                if (regionOutcome == "Unstructured") { batchOutcome = "Unstructured"; batchErr ??= regTel?.ErrorMessage ?? result.Warning; }
                                var needsReview = result.Confidence < policy.NeedsReviewThreshold || !validation.IsValid;
                                var valWarning = regTel?.ValidationWarning ?? (validation.IsValid ? null : validation.FailureReason);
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
                                    result.MarkdownText, page, sectionTitle, true, result.Confidence, needsReview,
                                    meta with { FigureUrl = null }, null, kept.AssetName);
                                materialByOrder[orderIdx] = new ParsedSegment(
                                    result.MarkdownText, page, sectionTitle, true, result.Confidence, needsReview, meta);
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

                var completedDiag = new OcrPageDiagnostics(
                    page, stage2.ImageWidthPx, stage2.ImageHeightPx, "LayoutDecoupledVision",
                    Path.GetFileName(policy.LayoutModelPath), policy.CropPaddingPx, policy.MaxRegionsPerBatch,
                    stage2.RawDetections.Count, stage2.DiscardedNoiseCount, stage2.DuplicateCount, stage2.KeptRegions.Count,
                    cacheHits, cacheMisses, pageOutcome, pageError,
                    new OcrPipelineTimings(stage1Artifacts[page - 1]?.RenderDurationMs ?? 0, stage2.OnnxMs, stage2.XyCutMs, stage2.CropMs, ocrSw.ElapsedMilliseconds),
                    stage2.RawDetections, inspectedRegions, batchDiagnostics, DateTimeOffset.UtcNow, policy.RenderScalePx);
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

    private async Task<byte[]> TryRenderHighDpiCropAsync(
        string pdfPath,
        string workDir,
        int page,
        int stage1WidthPx,
        int stage1HeightPx,
        LayoutRegion region,
        RuntimePolicy policy,
        byte[] fallbackCropBytes,
        CancellationToken ct)
    {
        var maxDim = Math.Max(stage1WidthPx, stage1HeightPx);
        if (maxDim <= 0) return fallbackCropBytes;

        var scale = (double)policy.HighDpiRegionScalePx / maxDim;
        var scaledPageW = (int)Math.Round(stage1WidthPx * scale);
        var scaledPageH = (int)Math.Round(stage1HeightPx * scale);
        if (scaledPageW <= 0 || scaledPageH <= 0) return fallbackCropBytes;

        var pad = (int)Math.Round(policy.CropPaddingPx * scale);
        var x = Math.Clamp((int)Math.Floor(region.Left * scale) - pad, 0, Math.Max(0, scaledPageW - 1));
        var y = Math.Clamp((int)Math.Floor(region.Top * scale) - pad, 0, Math.Max(0, scaledPageH - 1));
        var r = Math.Clamp((int)Math.Ceiling(region.Right * scale) + pad, x + 1, scaledPageW);
        var b = Math.Clamp((int)Math.Ceiling(region.Bottom * scale) + pad, y + 1, scaledPageH);
        var cropRect = (x, y, Math.Max(1, r - x), Math.Max(1, b - y));

        try
        {
            var rendered = await renderer.RenderPageAsync(workDir, pdfPath, page, ct, cropRect, policy.HighDpiRegionScalePx);
            if (rendered.Bytes.Length == 0 || rendered.Bytes.LongLength > OcrPageProcessor.MaxImageBytes)
                return fallbackCropBytes;
            var info = SKBitmap.DecodeBounds(rendered.Bytes);
            return info.Width > 0 && info.Height > 0 ? rendered.Bytes : fallbackCropBytes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return fallbackCropBytes;
        }
    }

    private async Task<RuntimePolicy> ResolveRuntimePolicyAsync(CancellationToken ct)
    {
        var limits = options.Value;
        var effective = settingsProvider is not null ? await settingsProvider.GetCurrentAsync(ct) : null;
        var cropPaddingPx = effective?.RegionCropPaddingPx ?? limits.RegionCropPaddingPx;
        var maxRegionsPerBatch = effective?.MaxRegionsPerBatch ?? limits.MaxRegionsPerBatch;
        var maxRegionsPerPage = effective?.MaxRegionsPerPage ?? limits.MaxRegionsPerPage;
        var needsReviewThreshold = effective?.NeedsReviewThreshold ?? limits.NeedsReviewThreshold;
        var maxOcrPagesPerFile = effective?.MaxOcrPagesPerFile ?? limits.MaxOcrPagesPerFile;
        if (OcrIngestionScope.CurrentAccountId is Guid acctId && scopeFactory is not null)
        {
            using var scope = scopeFactory.CreateScope();
            var account = await scope.ServiceProvider.GetRequiredService<IDocumentStore>().GetAccountByIdAsync(acctId, ct);
            if (account?.MaxOcrPagesPerFile is int acctMaxPages)
                maxOcrPagesPerFile = Math.Min(maxOcrPagesPerFile, acctMaxPages);
        }
        var ocrParallelism = effective?.OcrParallelism ?? limits.OcrParallelism;
        var renderScalePx = effective?.RenderScalePx ?? limits.RenderScalePx;
        var highDpiScalePx = limits.HighDpiRegionScalePx <= renderScalePx
            ? 0
            : Math.Clamp(limits.HighDpiRegionScalePx, renderScalePx, 4000);
        var popplerConcurrency = Math.Clamp(limits.PopplerConcurrency, 1, 4);
        var layoutConfidence = effective?.LayoutConfidenceThreshold ?? limits.LayoutConfidenceThreshold;
        if (maxRegionsPerBatch is < 1 or > OcrPageProcessor.MaxImages || cropPaddingPx is < 0 or > 200)
            throw new InvalidOperationException("Invalid OCR region limits.");

        var ai = aiOptions?.Value;
        return new RuntimePolicy(
            cropPaddingPx,
            maxRegionsPerBatch,
            maxRegionsPerPage,
            needsReviewThreshold,
            maxOcrPagesPerFile,
            ocrParallelism,
            renderScalePx,
            highDpiScalePx,
            popplerConcurrency,
            layoutConfidence,
            limits.LayoutModelPath,
            limits.MinImageDimensionPx,
            limits.MinImageBytes,
            ai?.Provider ?? "",
            ai?.ChatModel ?? "",
            ai?.BaseUrl ?? "",
            ai?.OcrEscalationProvider ?? "",
            ai?.OcrEscalationModel ?? "");
    }

    private string ComputeStage2ConfigHash(RuntimePolicy policy)
    {
        var modelSig = GetModelSignature(detector, policy.LayoutModelPath);
        var payload = FormattableString.Invariant(
            $"s2|v2|{modelSig}|{policy.LayoutConfidenceThreshold:R}|{policy.CropPaddingPx}|{policy.MinImageDimensionPx}|{policy.MinImageBytes}|{policy.MaxRegionsPerPage}|{policy.RenderScalePx}|{policy.HighDpiRegionScalePx}");
        return HashPrefix32(payload);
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
            $"s3|v2|{stage2Hash}|{policy.AiProvider}|{policy.AiChatModel}|{policy.AiBaseUrl}|{policy.OcrEscalationProvider}|{policy.OcrEscalationModel}|{OcrQualityValidator.ValidatorVersion}|{policy.MaxRegionsPerBatch}|{policy.NeedsReviewThreshold:R}|{policy.MaxOcrPagesPerFile}|{promptSig}");
        return HashPrefix32(payload);
    }

    private static string GetModelSignature(ILayoutDetector detector, string modelPath)
    {
        if (!string.IsNullOrWhiteSpace(modelPath) && File.Exists(modelPath))
        {
            var info = new FileInfo(modelPath);
            var key = (info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
            return ModelHashCache.GetOrAdd(key, static k =>
            {
                using var fs = File.OpenRead(k.Path);
                return Convert.ToHexStringLower(SHA256.HashData(fs));
            });
        }
        return detector.GetType().FullName ?? "detector";
    }

    private static string HashPrefix32(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];

    public static double[] PdfBox(LayoutRegion region, int pixelWidth, int pixelHeight,
        double left, double bottom, double width, double height, int rotation = 0)
    {
        (double X, double Y) Point(double x, double y) => rotation switch
        {
            0 => (left + x / pixelWidth * width, bottom + (1 - y / pixelHeight) * height),
            90 => (left + y / pixelHeight * width, bottom + x / pixelWidth * height),
            180 => (left + (1 - x / pixelWidth) * width, bottom + y / pixelHeight * height),
            270 => (left + (1 - y / pixelHeight) * width, bottom + (1 - x / pixelWidth) * height),
            _ => throw new InvalidDataException("Unsupported PDF rotation.")
        };
        var a = Point(region.Left, region.Top);
        var b = Point(region.Right, region.Bottom);
        return [Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)];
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

    private sealed record PageGeometry(double Left, double Bottom, double Width, double Height, int Rotation);

    private sealed record RuntimePolicy(
        int CropPaddingPx,
        int MaxRegionsPerBatch,
        int MaxRegionsPerPage,
        double NeedsReviewThreshold,
        int MaxOcrPagesPerFile,
        int OcrParallelism,
        int RenderScalePx,
        int HighDpiRegionScalePx,
        int PopplerConcurrency,
        double LayoutConfidenceThreshold,
        string LayoutModelPath,
        int MinImageDimensionPx,
        int MinImageBytes,
        string AiProvider,
        string AiChatModel,
        string AiBaseUrl,
        string OcrEscalationProvider,
        string OcrEscalationModel);
}
