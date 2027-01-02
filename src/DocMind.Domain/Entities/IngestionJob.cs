namespace DocMind.Domain.Entities;

public enum IngestionJobStatus
{
    Queued = 0,
    Processing = 1,
    Ready = 2,
    Failed = 3,
    Uploading = 4
}

public sealed class IngestionJob
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid? AccountId { get; init; }
    public string OwnerUserId { get; set; } = AccessOwnership.SystemOwner;
    public DocumentVisibility Visibility { get; set; } = DocumentVisibility.PrivateOwnerOnly;
    public required string FileName { get; init; }
    public required string ContentType { get; init; }
    public long FileSizeBytes { get; init; }
    public required string ContentHash { get; init; }
    public required string StagingPath { get; set; }
    public IngestionJobStatus Status { get; set; } = IngestionJobStatus.Queued;
    public int Attempts { get; set; }
    public int? ProcessedPages { get; set; }
    public int? TotalPages { get; set; }
    public string? StartStage { get; set; }
    public string? CurrentStage { get; set; }
    public string? StageProgressJson { get; set; }
    public string? RouteSummaryJson { get; set; }
    public string? LayoutStatsJson { get; set; }
    public string? CheckpointJson { get; set; }
    public DateTimeOffset? LockedUntilUtc { get; set; }
    public Guid? LeaseId { get; set; }
    public string? TraceParent { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAtUtc { get; set; }
}
