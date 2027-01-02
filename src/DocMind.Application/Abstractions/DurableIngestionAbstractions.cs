using DocMind.Domain.Entities;

namespace DocMind.Application.Abstractions;

public sealed record PdfLayoutStats(
    int TotalRegionsDetected,
    int DiscardedNoiseRegions,
    int OcrRegionsProcessed,
    int OcrCacheHits,
    int DuplicateSegments);

public sealed record PageProgress(
    int ProcessedPages,
    int TotalPages,
    string RouteSummaryJson,
    string? LayoutStatsJson = null,
    string? CurrentStage = null,
    string? StageProgressJson = null);
public sealed record IngestionLease(Guid JobId, Guid TenantId, Guid LeaseId, string OwnerUserId = AccessOwnership.SystemOwner);
public sealed record UploadReservation(KnowledgeDocument Document, IngestionJob? Job, bool Deduplicated);

public interface IIngestionLeaseRunner
{
    Task RunAsync(IngestionLease lease, CancellationToken ct);
}

public interface IDurableIngestionStore
{
    Task<UploadReservation> ReserveUploadAsync(KnowledgeDocument document, IngestionJob job, Guid? replacesDocumentId,
        int? maxLogicalDocuments, CancellationToken ct = default, bool reprocess = false);
    Task<bool> SaveProgressAsync(IngestionLease lease, PageProgress progress, string checkpoint, CancellationToken ct = default);
    Task<bool> SaveStageProgressAsync(IngestionLease lease, string currentStage, string stageProgressJson, CancellationToken ct = default);
    Task<bool> HasContentHashReferenceAsync(Guid tenantId, string contentHash, CancellationToken ct = default, string? cacheOwnerKey = null);
    Task<bool> PublishUploadAsync(Guid jobId, CancellationToken ct = default);
    Task<IReadOnlyList<IngestionJob>> ListUnfinishedUploadsAsync(DateTimeOffset before, CancellationToken ct = default);
    Task AbandonUploadAsync(Guid jobId, string error, CancellationToken ct = default);
    Task<IngestionLease?> ClaimAsync(TimeSpan duration, Guid? jobId = null, CancellationToken ct = default);
    Task<bool> RenewAsync(IngestionLease lease, TimeSpan duration, CancellationToken ct = default);
    Task<bool> FinalizeAsync(IngestionLease lease, KnowledgeDocument document, CancellationToken ct = default);
    Task<bool> FailAsync(IngestionLease lease, string error, CancellationToken ct = default);
    Task<IReadOnlyList<ObjectDeletionIntent>> ListObjectDeletionsAsync(CancellationToken ct = default);
    Task MarkObjectDeletionCompleteAsync(Guid documentId, CancellationToken ct = default);
}

public sealed class DocumentVersionConflictException(string message) : InvalidOperationException(message);

public sealed class LogicalDocumentQuotaException(int limit) : InvalidOperationException($"Document limit ({limit}) reached.");
