namespace DocMind.Domain.Entities;

public enum DocumentStatus
{
    Processing = 0,
    Indexed = 1,
    Failed = 2
}

public enum IngestionJobStatus
{
    Queued = 0,
    Processing = 1,
    Ready = 2,
    Failed = 3,
    Uploading = 4
}

public enum AccountRole
{
    Recruiter = 0,
    Admin = 1
}

public sealed class Notebook
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public required string Title { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class KnowledgeDocument
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; set; }
    public required string FileName { get; init; }
    public required string ContentType { get; init; }
    public required string ContentHash { get; init; }
    public string LogicalDocKey { get; set; } = "";
    public int Version { get; set; } = 1;
    public bool IsActive { get; set; } = true;
    public Guid? ReplacesDocumentId { get; set; }
    public string? OriginalObjectKey { get; set; }
    public Guid? AssetAttemptId { get; set; }
    public long FileSizeBytes { get; init; }
    public DocumentStatus Status { get; set; } = DocumentStatus.Processing;
    public bool IsSelected { get; set; } = true;
    public int ChunkCount { get; set; }
    public int? OriginalPageCount { get; set; }
    public int? IndexedPageCount { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset? DeletedFromWorkspaceAtUtc { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public List<DocumentChunk> Chunks { get; init; } = [];
    public List<DocumentNode> Nodes { get; init; } = [];
    public List<SpreadsheetSheet> Sheets { get; init; } = [];
    public long TreeRevision { get; set; }
    public bool SummaryPending { get; set; }
}

public sealed class IngestionJob
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid? AccountId { get; init; }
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
    public string? ErrorMessage { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAtUtc { get; set; }
}

public sealed class ProvisionedAccount
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Label { get; set; }
    public string? Email { get; set; }
    public string? PasswordHash { get; set; }
    public AccountRole Role { get; init; } = AccountRole.Recruiter;
    public Guid TenantId { get; init; } = Guid.NewGuid();
    public required string InviteTokenHash { get; set; }
    public DateTimeOffset? InviteRedeemedAtUtc { get; set; }
    public int MaxNotebooks { get; set; } = 3;
    public int MaxDocuments { get; set; } = 10;
    public long MaxFileSizeBytes { get; set; } = 10 * 1024 * 1024;
    public int MaxRequestsPerDay { get; set; } = 50;
    public int? MaxOcrPagesPerFile { get; set; }
    public int? MaxOcrPagesPerDay { get; set; }
    public int? MaxTotalOcrPages { get; set; }
    public int TotalOcrPagesUsed { get; set; }
    public int RequestsUsedToday { get; set; }
    public DateTimeOffset QuotaResetAtUtc { get; set; } = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
    public DateTimeOffset ExpiresAtUtc { get; set; } = DateTimeOffset.UtcNow.AddHours(72);
    public bool IsRevoked { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public enum StudioArtifactType
{
    Summary = 0,
    Faq = 1,
    StudyGuide = 2,
    Mindmap = 3
}

public sealed class StudioArtifact
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; init; }
    public StudioArtifactType Type { get; init; }
    public required string Title { get; init; }
    public required string Content { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class Note
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; init; }
    public required string Title { get; set; }
    public required string Content { get; set; }
    public bool IsPinnedAsSource { get; set; }
    public Guid? SourceDocumentId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class ChatSession
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; init; }
    public required string Title { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class StoredChatMessage
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid SessionId { get; init; }
    public required string Role { get; init; }
    public required string Content { get; init; }
    public string? CitationsJson { get; set; }
    public string? MetricsJson { get; set; }
    public int TokenEstimate { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class EvalRun
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public required string Provider { get; init; }
    public bool RerankEnabled { get; init; }
    public int TopK { get; init; }
    public double RecallAtK { get; init; }
    public double MeanReciprocalRank { get; init; }
    public double AvgRetrievalMs { get; init; }
    public double? FaithfulnessScore { get; init; }
    public double? CitationAccuracy { get; init; }
    public required string ReportJson { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
