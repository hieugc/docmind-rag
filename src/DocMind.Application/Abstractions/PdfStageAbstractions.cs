using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.Application.Abstractions;

public enum IngestionStage
{
    Auto = 0,
    Render = 1,
    Layout = 2,
    Ocr = 3,
    Embed = 4
}

public static class IngestionStageExtensions
{
    public static bool TryParseWire(string? value, out IngestionStage stage)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            stage = IngestionStage.Auto;
            return true;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "auto":
                stage = IngestionStage.Auto;
                return true;
            case "render":
                stage = IngestionStage.Render;
                return true;
            case "layout":
                stage = IngestionStage.Layout;
                return true;
            case "ocr":
                stage = IngestionStage.Ocr;
                return true;
            case "embed":
                stage = IngestionStage.Embed;
                return true;
            default:
                stage = IngestionStage.Auto;
                return false;
        }
    }

    public static string ToWireName(this IngestionStage stage) => stage switch
    {
        IngestionStage.Render => "render",
        IngestionStage.Layout => "layout",
        IngestionStage.Ocr => "ocr",
        IngestionStage.Embed => "embed",
        _ => "auto"
    };

    public static string ToDisplayName(this IngestionStage stage) => stage switch
    {
        IngestionStage.Render => "Render",
        IngestionStage.Layout => "Layout",
        IngestionStage.Ocr => "Ocr",
        IngestionStage.Embed => "Embed",
        _ => "Auto"
    };
}

public sealed record PdfStageMetric(
    string Status,
    int Completed,
    int Total,
    int Cached,
    long DurationMs,
    string? Error = null);

public sealed record PdfStageSummary(
    PdfStageMetric Render,
    PdfStageMetric Layout,
    PdfStageMetric Ocr,
    PdfStageMetric Embed);

public sealed record Stage1PageArtifact(
    int PageNumber,
    double PdfWidthPts,
    double PdfHeightPts,
    double BoxLeftPts,
    double BoxBottomPts,
    int ImageWidthPx,
    int ImageHeightPx,
    string PngObjectKey,
    string PngSha256,
    long PngByteLength,
    long RenderDurationMs);

public sealed record Stage2KeptRegion(
    int OrderIndex,
    int RawIndex,
    string RegionType,
    double Left,
    double Top,
    double Right,
    double Bottom,
    IReadOnlyList<double> Bbox,
    double Confidence,
    int? FigureIndex,
    string AssetName,
    string CropObjectKey,
    string CropSha256,
    long CropByteLength);

public sealed record Stage2PageArtifact(
    int PageNumber,
    int ImageWidthPx,
    int ImageHeightPx,
    int DiscardedNoiseCount,
    int DuplicateCount,
    long OnnxMs,
    long XyCutMs,
    long CropMs,
    string PreviewObjectKey,
    string PreviewSha256,
    long PreviewByteLength,
    IReadOnlyList<OcrRawDetection> RawDetections,
    IReadOnlyList<Stage2KeptRegion> KeptRegions);

public sealed record Stage3SegmentData(
    string Text,
    int? PageNumber,
    string? SectionTitle,
    bool IsOcr,
    double? OcrConfidence,
    bool NeedsReview,
    DocumentSourceMeta? SourceMeta,
    IReadOnlyList<DocumentBranch>? TreePath,
    string? AssetName);

public sealed record Stage3PageArtifact(
    int PageNumber,
    string RouteName,
    bool NeedsReview,
    long VisionOcrMs,
    IReadOnlyList<Stage3SegmentData> Segments,
    OcrPageDiagnostics Diagnostics);

public sealed record Stage3SegmentsManifest(
    int TotalPages,
    string Stage2ConfigHash,
    string Stage3ConfigHash,
    DateTimeOffset CompletedAtUtc,
    IReadOnlyList<Stage3PageArtifact> Pages,
    int? OriginalPageCount = null,
    int? IndexedPageCount = null);

public sealed record Stage4ChunkVector(
    int ChunkIndex,
    string InputSha256,
    float[] Embedding);

public sealed record Stage4EmbedManifest(
    string Stage3ConfigHash,
    string Stage4ConfigHash,
    DateTimeOffset CompletedAtUtc,
    IReadOnlyList<Stage4ChunkVector> Chunks);

public interface IPdfStageStore
{
    Task<Stage1PageArtifact?> TryGetStage1PageAsync(Guid tenantId, string contentHash, int renderScalePx, int pageNumber, CancellationToken ct = default);
    Task SaveStage1PageAsync(Guid tenantId, string contentHash, int renderScalePx, Stage1PageArtifact artifact, byte[] pagePng, CancellationToken ct = default);
    Task<byte[]?> OpenStage1ImageAsync(Stage1PageArtifact artifact, CancellationToken ct = default);

    Task<Stage2PageArtifact?> TryGetStage2PageAsync(Guid tenantId, string contentHash, string stage2ConfigHash, int pageNumber, CancellationToken ct = default);
    Task SaveStage2PageAsync(
        Guid tenantId,
        string contentHash,
        string stage2ConfigHash,
        Stage2PageArtifact artifact,
        byte[] previewPng,
        IReadOnlyList<(string AssetName, byte[] CropPng)> crops,
        CancellationToken ct = default);

    Task<byte[]?> ReadObjectBytesAsync(string objectKey, string? expectedSha256 = null, CancellationToken ct = default);

    Task<Stage3PageArtifact?> TryGetStage3PageAsync(Guid tenantId, string contentHash, string stage3ConfigHash, int pageNumber, CancellationToken ct = default);
    Task SaveStage3PageAsync(Guid tenantId, string contentHash, string stage3ConfigHash, Stage3PageArtifact artifact, CancellationToken ct = default);

    Task<Stage3SegmentsManifest?> TryGetStage3ManifestAsync(Guid tenantId, string contentHash, string? stage3ConfigHash, bool allowLatestFallback, CancellationToken ct = default);
    Task SaveStage3ManifestAsync(Guid tenantId, string contentHash, string stage3ConfigHash, Stage3SegmentsManifest manifest, CancellationToken ct = default);

    Task<Stage4EmbedManifest?> TryGetStage4Async(Guid tenantId, string contentHash, string stage4ConfigHash, CancellationToken ct = default);
    Task SaveStage4Async(Guid tenantId, string contentHash, string stage4ConfigHash, Stage4EmbedManifest manifest, CancellationToken ct = default);

    Task InvalidateFromStageAsync(Guid tenantId, string contentHash, IngestionStage fromStage, CancellationToken ct = default, string? cacheOwnerKey = null);
    Task DeleteContentStagesAsync(Guid tenantId, string contentHash, CancellationToken ct = default, string? cacheOwnerKey = null);
}

public interface IStageAwarePdfParser : IDocumentParser
{
    Task<string> ComputeStage3ConfigHashAsync(PromptSession? prompts, CancellationToken ct = default);

    Task<IReadOnlyList<ParsedSegment>> HydrateReusedStage3Async(
        IPdfStageStore stageStore,
        Guid tenantId,
        Guid documentId,
        string contentHash,
        Stage3SegmentsManifest manifest,
        CancellationToken ct = default);
}
