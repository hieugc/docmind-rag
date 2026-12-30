using System.Collections.Concurrent;
using System.Diagnostics;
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

public sealed partial class LayoutDecoupledPdfParser(ILayoutDetector detector, IOcrService ocr,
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
        if (await readiness.GetUnavailableReasonAsync(ct) is { } reason) throw new InvalidOperationException("OCR_ENGINE_UNAVAILABLE: " + reason);
        var policy = await ResolveRuntimePolicyAsync(ct);
        var work = Directory.CreateTempSubdirectory("docmind-layout-pdf-");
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

            return DocumentTextPostProcessor.LinkCrossPageTables(results.SelectMany(r => r).ToArray());
        }
        finally
        {
            work.Delete(recursive: true);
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
