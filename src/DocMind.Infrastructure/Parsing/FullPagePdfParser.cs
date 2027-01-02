using System.Diagnostics;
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

/// <summary>
/// Two-stage pixel-only PDF parser (<c>fullpage_v2</c>) that renders uncropped pages via Poppler
/// and transcribes each entire page via Vision OCR without YOLO layout cropping, then splits
/// prose, HTML/Markdown tables, and display formulas using <see cref="MarkdownAwareTextChunker.SplitIntoTypedSegments"/>.
/// </summary>
public sealed class FullPagePdfParser(
    IOcrService ocr,
    IPdfPageRenderer renderer,
    PdfEngineReadiness readiness,
    IOcrPageStorage storage,
    IOptions<IngestionOptions> options,
    IOcrPageDiagnosticsStore? diagnostics = null,
    ISystemSettingsProvider? settingsProvider = null,
    IOptions<AiOptions>? aiOptions = null,
    IServiceScopeFactory? scopeFactory = null,
    IVisualCodeDecoder? visualCodeDecoder = null) : IStageAwarePdfParser
{
    public const string PipelineMode = "fullpage_v2";
    private const string SkippedStage2Hash = "fullpage_v2_skipped";

    public bool CanParse(string fileName, string contentType) =>
        Path.GetExtension(fileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
        || contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);

    public async Task<string> ComputeStage3ConfigHashAsync(PromptSession? prompts, CancellationToken ct = default)
    {
        var policy = await ResolveRuntimePolicyAsync(ct);
        return await ComputeStage3HashAsync(policy, prompts, ct);
    }

    public async Task<IReadOnlyList<ParsedSegment>> HydrateReusedStage3Async(
        IPdfStageStore stageStore,
        Guid tenantId,
        Guid documentId,
        string contentHash,
        Stage3SegmentsManifest manifest,
        CancellationToken ct = default)
    {
        var policy = await ResolveRuntimePolicyAsync(ct);
        var allSegments = new List<ParsedSegment>();
        foreach (var pageArtifact in manifest.Pages.OrderBy(p => p.PageNumber))
        {
            ct.ThrowIfCancellationRequested();
            byte[]? previewBytes = null;
            var stage1 = await stageStore.TryGetStage1PageAsync(tenantId, contentHash, policy.RenderScalePx, pageArtifact.PageNumber, ct);
            if (stage1 is not null)
                previewBytes = await stageStore.OpenStage1ImageAsync(stage1, ct);

            if (storage is ObjectOcrPageStorage objStorage && previewBytes is not null)
                await objStorage.SavePreviewAsync(pageArtifact.PageNumber, previewBytes, ct);
            if (diagnostics is not null)
                await diagnostics.SavePageDiagnosticsAsync(tenantId, documentId, pageArtifact.Diagnostics, previewBytes, ct);

            foreach (var seg in pageArtifact.Segments)
            {
                allSegments.Add(new ParsedSegment(
                    seg.Text,
                    seg.PageNumber,
                    seg.SectionTitle,
                    seg.IsOcr,
                    seg.OcrConfidence,
                    seg.NeedsReview,
                    seg.SourceMeta,
                    seg.TreePath));
            }
        }

        return allSegments;
    }

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        if (await readiness.GetUnavailableReasonAsync(ct) is { } reason)
            throw new InvalidOperationException("OCR_ENGINE_UNAVAILABLE: " + reason);

        var policy = await ResolveRuntimePolicyAsync(ct);
        var work = Directory.CreateTempSubdirectory("docmind-fullpage-pdf-");
        try
        {
            var source = Path.Combine(work.FullName, "input.pdf");
            await using (var output = File.Create(source)) await content.CopyToAsync(output, ct);

            PdfDocument pdf;
            try
            {
                pdf = PdfDocument.Open(source);
            }
            catch (UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException ex)
            {
                throw new InvalidDataException(
                    "This PDF is password-protected. Remove the password and upload again.", ex);
            }

            using var ownedPdf = pdf;
            var originalTotalPages = pdf.NumberOfPages;
            var maxPagesAllowed = policy.MaxOcrPagesPerFile;
            if (maxPagesAllowed <= 0)
                OcrIngestionScope.CheckFileAllowance(0);

            OcrIngestionScope.MarkLayoutPipeline();
            var totalPages = Math.Min(originalTotalPages, maxPagesAllowed);
            OcrIngestionScope.RecordPageBounds(originalTotalPages, totalPages);

            // PdfPig is used strictly for page geometry, never embedded text extraction.
            var geometry = Enumerable.Range(1, totalPages).Select(n =>
            {
                var page = pdf.GetPage(n);
                var box = page.CropBox.Bounds;
                return new PageGeometry(box.Left, box.Bottom, box.Width, box.Height);
            }).ToArray();

            var stageCtx = OcrIngestionScope.StageContext;
            var stageStore = stageCtx?.StageStore;
            stageCtx?.Tracker.InitializeTotalPages(totalPages);

            var stage3Hash = await ComputeStage3HashAsync(policy, OcrIngestionScope.Prompts, ct);
            if (stageCtx is not null)
                stageCtx.ResolvedStage3ConfigHash = stage3Hash;

            // Stage 1: Poppler full-page render
            var stage1Artifacts = new Stage1PageArtifact[totalPages];
            var stage1Pngs = new byte[]?[totalPages];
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
                            stage1Artifacts[page - 1] = cached;
                            stageCtx.Tracker.RecordPage(IngestionStage.Render, cached: true, 0);
                            await stageCtx.ReportAsync(null, token);
                            return;
                        }
                    }

                    var sw = Stopwatch.StartNew();
                    var png = await renderer.RenderPageAsync(work.FullName, source, page, token);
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
                    else
                    {
                        stage1Pngs[page - 1] = png.Bytes;
                    }

                    stage1Artifacts[page - 1] = artifact;
                    if (stageCtx is not null)
                    {
                        stageCtx.Tracker.RecordPage(IngestionStage.Render, cached: false, sw.ElapsedMilliseconds);
                        await stageCtx.ReportAsync(null, token);
                    }
                });

            // Stage 2: Layout explicitly skipped in fullpage_v2 while preserving 4-stage wire shape.
            if (stageCtx is not null)
            {
                stageCtx.Tracker.MarkStageSkipped(IngestionStage.Layout, totalPages);
                await stageCtx.ReportAsync(null, ct);
            }

            // Stage 3: Full-page uncropped Vision OCR
            stageCtx?.Tracker.SetActive(IngestionStage.Ocr);
            if (stageCtx is not null) await stageCtx.ReportAsync(null, ct);

            var stage3Artifacts = new Stage3PageArtifact[totalPages];
            var results = new IReadOnlyList<ParsedSegment>[totalPages];
            var statsLock = new object();
            var completedPages = new HashSet<int>();
            var routeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var reviewPages = new SortedSet<int>();
            var totalCacheHits = 0;

            void RecordStats(Stage3PageArtifact artifact)
            {
                lock (statsLock)
                {
                    completedPages.Add(artifact.PageNumber);
                    routeCounts[artifact.RouteName] = routeCounts.GetValueOrDefault(artifact.RouteName) + 1;
                    if (artifact.NeedsReview) reviewPages.Add(artifact.PageNumber);
                    totalCacheHits += artifact.Diagnostics.CacheHits;
                }
            }

            PageProgress SnapshotProgress()
            {
                lock (statsLock)
                {
                    var summary = new PdfRouteSummary(new Dictionary<string, int>(routeCounts, StringComparer.Ordinal), [.. reviewPages]);
                    var layout = new PdfLayoutStats(completedPages.Count, 0, completedPages.Count, totalCacheHits, 0);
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
                    var activeDocId = OcrIngestionScope.CurrentDocumentId;
                    var activeTenantId = OcrIngestionScope.CurrentTenantId;
                    var s1 = stage1Artifacts[page - 1];

                    if (stageStore is not null && stageCtx is not null)
                    {
                        var cachedStage3 = await stageStore.TryGetStage3PageAsync(
                            stageCtx.TenantId, stageCtx.ContentHash, stage3Hash, page, token);
                        if (cachedStage3 is not null)
                        {
                            var previewBytes = stage1Pngs[page - 1] ?? await stageStore.OpenStage1ImageAsync(s1, token);
                            stage1Pngs[page - 1] = null;
                            if (storage is ObjectOcrPageStorage objStorage && previewBytes is not null)
                                await objStorage.SavePreviewAsync(page, previewBytes, token);
                            if (diagnostics is not null && activeDocId is Guid dId && activeTenantId is Guid tId)
                                await diagnostics.SavePageDiagnosticsAsync(tId, dId, cachedStage3.Diagnostics, previewBytes, token);

                            results[page - 1] = cachedStage3.Segments.Select(seg => new ParsedSegment(
                                seg.Text, seg.PageNumber, seg.SectionTitle, seg.IsOcr, seg.OcrConfidence, seg.NeedsReview, seg.SourceMeta, seg.TreePath)).ToArray();
                            stage3Artifacts[page - 1] = cachedStage3;
                            RecordStats(cachedStage3);
                            stageCtx.Tracker.RecordPage(IngestionStage.Ocr, cached: true, 0);
                            await stageCtx.ReportAsync(SnapshotProgress(), token);
                            return;
                        }
                    }

                    var pagePng = stage1Pngs[page - 1]
                        ?? (stageStore is not null ? await stageStore.OpenStage1ImageAsync(s1, token) : null)
                        ?? throw new InvalidDataException($"Stage 1 rendered image missing for page {page}.");
                    stage1Pngs[page - 1] = null;

                    var pageMeta = new DocumentSourceMeta(Page: page, Bbox: null, RegionType: "full_page", ExtractionMethod: PipelineMode);
                    var pageImage = new OcrPageImageData(pagePng, "image/png", pageMeta);
                    var extractedCodes = visualCodeDecoder is not null ? visualCodeDecoder.Decode(pagePng) : [];
                    if (activeDocId is Guid saveDocId)
                        await storage.SavePageImagesAsync(saveDocId, page, [pageImage], token);
                    if (storage is ObjectOcrPageStorage previewStore)
                        await previewStore.SavePreviewAsync(page, pagePng, token);

                    var telemetry = new OcrBatchTelemetry(1);
                    var ocrSw = Stopwatch.StartNew();
                    var pageOutcome = "Ready";
                    string? pageError = null;
                    OcrResult assessed;
                    IReadOnlyList<ParsedSegment> pageSegments = [];
                    OcrInspectedRegion inspectedRegion;
                    OcrBatchDiagnostic batchDiag;

                    try
                    {
                        IReadOnlyList<OcrResult> extracted;
                        using (OcrIngestionScope.BeginBatchTelemetry(telemetry))
                            extracted = await OcrPageProcessor.ExtractAsync(ocr, [pageImage], page, $"{fileName}, page {page}", token, bypassOcrCache);
                        if (extracted.Count != 1)
                            throw new InvalidDataException("Full-page Vision OCR did not return a page result.");

                        assessed = OcrQualityValidator.Assess(extracted[0], "full_page", policy.NeedsReviewThreshold, ignoreScalarConfidence: true);
                        var indexText = VisualCodeEnrichment.AppendMissingCodes(
                            OcrQualityValidator.IndexText(assessed), extractedCodes);
                        var regTel = telemetry.Regions[0];
                        var cacheHit = regTel?.CacheHit ?? assessed.CacheHit;
                        var regionOutcome = regTel?.Outcome ?? (string.IsNullOrWhiteSpace(assessed.MarkdownText) ? "Empty" : "Pass");
                        var needsReview = assessed.ForceNeedsReview;

                        pageSegments = MarkdownAwareTextChunker.SplitIntoTypedSegments(
                            indexText, page, isOcr: true, assessed.Confidence, needsReview, PipelineMode);
                        if (pageSegments.Any(s => s.NeedsReview))
                            needsReview = true;

                        inspectedRegion = new OcrInspectedRegion(
                            OrderIndex: 0, RawIndex: 0, RegionType: "full_page",
                            Left: 0, Top: 0, Right: s1.ImageWidthPx, Bottom: s1.ImageHeightPx,
                            Bbox: [0, 0, 1, 1], Confidence: Math.Round(assessed.Confidence, 4),
                            BatchIndex: 0, PromptTask: regTel?.PromptTask ?? "ocr.vision",
                            PromptVersion: regTel?.PromptVersion, PromptHash: regTel?.PromptHash,
                            CacheHit: cacheHit, Attempts: regTel?.Attempts ?? (cacheHit ? 0 : 1),
                            Outcome: regionOutcome, ErrorMessage: regTel?.ErrorMessage ?? assessed.Warning,
                            MarkdownText: assessed.MarkdownText, NeedsReview: needsReview, AssetName: "preview.png",
                            ValidationWarning: assessed.ValidationWarning ?? regTel?.ValidationWarning,
                            Escalated: regTel?.Escalated ?? false,
                            EscalationReason: regTel?.EscalationReason,
                            EscalatedModel: regTel?.EscalatedModel);
                        batchDiag = new OcrBatchDiagnostic(
                            0, Math.Max(telemetry.Attempts, cacheHit ? 0 : 1),
                            regionOutcome, cacheHit ? 1 : 0, cacheHit ? 0 : 1, [0],
                            regionOutcome == "Unstructured" ? (regTel?.ErrorMessage ?? assessed.Warning) : null);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        pageOutcome = "Failed";
                        pageError = ex.Message.Length > 200 ? ex.Message[..200] : ex.Message;
                        ocrSw.Stop();
                        if (diagnostics is not null && activeDocId is Guid dDocId && activeTenantId is Guid dTid && !token.IsCancellationRequested)
                        {
                            var failedDiag = new OcrPageDiagnostics(
                                page, s1.ImageWidthPx, s1.ImageHeightPx, "FullPageVision",
                                "none (fullpage_v2)", 0, 1,
                                1, 0, 0, 1, 0, 1, pageOutcome, pageError,
                                new OcrPipelineTimings(s1.RenderDurationMs, 0, 0, 0, ocrSw.ElapsedMilliseconds),
                                [], [], [], DateTimeOffset.UtcNow, policy.RenderScalePx);
                            await diagnostics.SavePageDiagnosticsAsync(dTid, dDocId, failedDiag, pagePng, CancellationToken.None);
                        }
                        throw;
                    }

                    ocrSw.Stop();
                    var pageDiag = new OcrPageDiagnostics(
                        page, s1.ImageWidthPx, s1.ImageHeightPx, "FullPageVision",
                        "none (fullpage_v2)", 0, 1,
                        1, 0, 0, 1,
                        inspectedRegion.CacheHit ? 1 : 0, inspectedRegion.CacheHit ? 0 : 1,
                        pageOutcome, pageError,
                        new OcrPipelineTimings(s1.RenderDurationMs, 0, 0, 0, ocrSw.ElapsedMilliseconds),
                        [], [inspectedRegion], [batchDiag], DateTimeOffset.UtcNow, policy.RenderScalePx,
                        extractedCodes.Count > 0 ? extractedCodes : null);

                    if (diagnostics is not null && activeDocId is Guid okDocId && activeTenantId is Guid okTid && !token.IsCancellationRequested)
                        await diagnostics.SavePageDiagnosticsAsync(okTid, okDocId, pageDiag, pagePng, CancellationToken.None);

                    var stage3Segs = pageSegments.Select(seg => new Stage3SegmentData(
                        seg.Text, seg.PageNumber, seg.SectionTitle, seg.IsOcr, seg.OcrConfidence,
                        seg.NeedsReview, seg.SourceMeta, seg.TreePath, "preview.png")).ToList();
                    var pageArtifact = new Stage3PageArtifact(
                        page, "FullPageVision",
                        stage3Segs.Count == 0 || stage3Segs.Any(s => s.NeedsReview),
                        ocrSw.ElapsedMilliseconds, stage3Segs, pageDiag);

                    stage3Artifacts[page - 1] = pageArtifact;
                    results[page - 1] = pageSegments;
                    RecordStats(pageArtifact);

                    if (stageStore is not null && stageCtx is not null)
                    {
                        await stageStore.SaveStage3PageAsync(stageCtx.TenantId, stageCtx.ContentHash, stage3Hash, pageArtifact, token);
                        stageCtx.Tracker.RecordPage(IngestionStage.Ocr, cached: false, ocrSw.ElapsedMilliseconds);
                        await stageCtx.ReportAsync(SnapshotProgress(), token);
                    }
                });

            if (stageStore is not null && stageCtx is not null)
            {
                var manifest = new Stage3SegmentsManifest(
                    totalPages, SkippedStage2Hash, stage3Hash, DateTimeOffset.UtcNow, stage3Artifacts,
                    originalTotalPages, totalPages);
                await stageStore.SaveStage3ManifestAsync(stageCtx.TenantId, stageCtx.ContentHash, stage3Hash, manifest, ct);
            }

            return DocumentTextPostProcessor.LinkCrossPageTables(results.SelectMany(r => r).ToArray());
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private async Task<string> ComputeStage3HashAsync(RuntimePolicy policy, PromptSession? prompts, CancellationToken ct)
    {
        var promptHash = "default";
        if (prompts is not null)
        {
            var pinned = await prompts.PinAsync("ocr.vision", ct);
            promptHash = $"{pinned.Version}:{pinned.Hash}";
        }
        var payload = FormattableString.Invariant(
            $"{PipelineMode}|{OcrQualityValidator.ValidatorVersion}|bc1|{policy.RenderScalePx}|{policy.AiProvider}|{policy.AiChatModel}|{policy.OcrEscalationProvider}|{policy.OcrEscalationModel}|{promptHash}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..24];
    }

    private async Task<RuntimePolicy> ResolveRuntimePolicyAsync(CancellationToken ct)
    {
        var limits = options.Value;
        var effective = settingsProvider is not null ? await settingsProvider.GetCurrentAsync(ct) : null;
        var maxOcrPagesPerFile = effective?.MaxOcrPagesPerFile ?? limits.MaxOcrPagesPerFile;
        if (OcrIngestionScope.CurrentAccountId is Guid acctId && scopeFactory is not null)
        {
            using var scope = scopeFactory.CreateScope();
            var account = await scope.ServiceProvider.GetRequiredService<IDocumentStore>().GetAccountByIdAsync(acctId, ct);
            if (account?.MaxOcrPagesPerFile is int acctMaxPages)
                maxOcrPagesPerFile = Math.Min(maxOcrPagesPerFile, acctMaxPages);
        }
        var ai = aiOptions?.Value;
        return new RuntimePolicy(
            effective?.NeedsReviewThreshold ?? limits.NeedsReviewThreshold,
            maxOcrPagesPerFile,
            effective?.OcrParallelism ?? limits.OcrParallelism,
            effective?.RenderScalePx ?? limits.RenderScalePx,
            Math.Clamp(limits.PopplerConcurrency, 1, 4),
            effective?.OcrProvider ?? ai?.Provider ?? "",
            effective?.OcrModel ?? ai?.ChatModel ?? "",
            ai?.OcrEscalationProvider ?? "",
            ai?.OcrEscalationModel ?? "");
    }

    private sealed record PageGeometry(double Left, double Bottom, double Width, double Height);

    private sealed record RuntimePolicy(
        double NeedsReviewThreshold,
        int MaxOcrPagesPerFile,
        int OcrParallelism,
        int RenderScalePx,
        int PopplerConcurrency,
        string AiProvider,
        string AiChatModel,
        string OcrEscalationProvider,
        string OcrEscalationModel);
}

/// <summary>
/// Production PDF parser dispatcher registered immediately after <see cref="PdfEngineReadiness"/>.
/// Defaults to <c>layout_v1</c> (<see cref="LayoutDecoupledPdfParser"/>) and switches cleanly to
/// <c>fullpage_v2</c> (<see cref="FullPagePdfParser"/>) via <c>Ingestion:OcrPipelineMode</c>.
/// </summary>
public sealed class SwitchingPdfParser(
    LayoutDecoupledPdfParser layoutParser,
    FullPagePdfParser fullPageParser,
    IOptions<IngestionOptions> options) : IStageAwarePdfParser
{
    private IStageAwarePdfParser Active => options.Value.IsFullPageMode ? fullPageParser : layoutParser;

    public bool CanParse(string fileName, string contentType) => Active.CanParse(fileName, contentType);

    public Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
        => Active.ParseAsync(content, fileName, ct);

    public Task<string> ComputeStage3ConfigHashAsync(PromptSession? prompts, CancellationToken ct = default)
        => Active.ComputeStage3ConfigHashAsync(prompts, ct);

    public Task<IReadOnlyList<ParsedSegment>> HydrateReusedStage3Async(
        IPdfStageStore stageStore,
        Guid tenantId,
        Guid documentId,
        string contentHash,
        Stage3SegmentsManifest manifest,
        CancellationToken ct = default)
        => Active.HydrateReusedStage3Async(stageStore, tenantId, documentId, contentHash, manifest, ct);
}
