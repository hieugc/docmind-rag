using DocMind.Domain.Entities;

namespace DocMind.Application.Abstractions;

public sealed record OcrRawDetection(
    int RawIndex,
    string RegionType,
    double Left,
    double Top,
    double Right,
    double Bottom,
    double Confidence,
    bool IsNoise,
    bool IsDuplicate,
    int? KeptOrderIndex,
    string? ReclassificationReason = null);

public sealed record OcrInspectedRegion(
    int OrderIndex,
    int RawIndex,
    string RegionType,
    double Left,
    double Top,
    double Right,
    double Bottom,
    IReadOnlyList<double>? Bbox,
    double Confidence,
    int BatchIndex,
    string? PromptTask,
    long? PromptVersion,
    string? PromptHash,
    bool CacheHit,
    int Attempts,
    string Outcome,
    string? ErrorMessage,
    string? MarkdownText,
    bool NeedsReview,
    string? AssetName,
    string? ValidationWarning = null,
    bool Escalated = false,
    string? EscalationReason = null,
    string? EscalatedModel = null);

public sealed record OcrBatchDiagnostic(
    int BatchIndex,
    int Attempts,
    string Outcome,
    int CacheHits,
    int CacheMisses,
    int[] RegionOrderIndices,
    string? ErrorMessage);

public sealed record OcrPipelineTimings(
    long PopplerMs,
    long OnnxMs,
    long XyCutMs,
    long CropMs,
    long VisionOcrMs);

public sealed record OcrPageDiagnostics(
    int PageNumber,
    int ImageWidth,
    int ImageHeight,
    string ExtractionMethod,
    string LayoutModelPath,
    int RegionCropPaddingPx,
    int MaxRegionsPerBatch,
    int TotalDetected,
    int DiscardedNoiseCount,
    int DuplicateCount,
    int KeptRegionCount,
    int CacheHits,
    int CacheMisses,
    string PageOutcome,
    string? ErrorMessage,
    OcrPipelineTimings Timings,
    IReadOnlyList<OcrRawDetection> RawDetections,
    IReadOnlyList<OcrInspectedRegion> Regions,
    IReadOnlyList<OcrBatchDiagnostic> Batches,
    DateTimeOffset CapturedAtUtc,
    int? RenderScalePx = null,
    IReadOnlyList<ExtractedVisualCode>? ExtractedCodes = null);

public sealed record AdminInspectedDocumentSummary(
    Guid DocumentId,
    Guid TenantId,
    Guid NotebookId,
    string NotebookTitle,
    string FileName,
    string ContentType,
    long FileSizeBytes,
    string DocumentStatus,
    int Version,
    bool IsActive,
    int ChunkCount,
    DateTimeOffset CreatedAtUtc,
    Guid? JobId,
    string? JobStatus,
    int Attempts,
    int ProcessedPages,
    int TotalPages,
    string? ErrorMessage,
    string? RouteSummaryJson,
    string? LayoutStatsJson,
    DateTimeOffset? JobCompletedAtUtc,
    string? StartStage = null,
    string? CurrentStage = null,
    string? StageProgressJson = null,
    bool IsWorkspaceDeleted = false,
    DateTimeOffset? DeletedFromWorkspaceAtUtc = null,
    string? OwnerUserId = null,
    string? OcrQualityStatus = null,
    int NeedsReviewPageCount = 0,
    string? OcrPipelineMode = null,
    long RowVersion = 0);

public sealed record AdminInspectorNotebookOption(Guid Id, Guid TenantId, string Title);

public sealed record AdminInspectorFilterData(
    IReadOnlyList<Guid> TenantIds,
    IReadOnlyList<AdminInspectorNotebookOption> Notebooks,
    IReadOnlyList<AdminInspectedDocumentSummary> Documents);

public interface IOcrPageDiagnosticsStore
{
    Task SavePageDiagnosticsAsync(
        Guid tenantId,
        Guid documentId,
        OcrPageDiagnostics diagnostics,
        byte[]? previewPng,
        CancellationToken ct = default);

    Task<OcrPageDiagnostics?> GetPageDiagnosticsAsync(
        Guid tenantId,
        Guid documentId,
        int pageNumber,
        CancellationToken ct = default);

    Task<(ObjectRead Read, string Mime)?> OpenPreviewAsync(
        Guid tenantId,
        Guid documentId,
        Guid? assetAttemptId,
        int pageNumber,
        CancellationToken ct = default);

    Task<IReadOnlyList<int>> ListDiagnosticPagesAsync(
        Guid tenantId,
        Guid documentId,
        CancellationToken ct = default);

    Task<IReadOnlyList<int>> ListStoredOcrPagesAsync(
        Guid tenantId,
        Guid documentId,
        Guid? assetAttemptId,
        CancellationToken ct = default);
}

public interface IAdminOcrInspectorStore
{
    Task<AdminInspectorFilterData> ListInspectorDocumentsAsync(
        Guid? tenantId,
        Guid? notebookId,
        string? status,
        CancellationToken ct = default,
        bool? needsReview = null);

    Task<(KnowledgeDocument Document, Notebook Notebook, IngestionJob? LatestJob, IReadOnlyList<DocumentChunk> Chunks)?> GetInspectorDocumentAsync(
        Guid documentId,
        CancellationToken ct = default);
}
