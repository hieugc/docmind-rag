namespace DocMind.Domain.Entities;

public enum DocumentStatus
{
    Processing = 0,
    Indexed = 1,
    Failed = 2
}

public sealed class KnowledgeDocument
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; set; }
    public string OwnerUserId { get; set; } = AccessOwnership.SystemOwner;
    public DocumentVisibility Visibility { get; set; } = DocumentVisibility.PrivateOwnerOnly;
    public string CacheOwnerKey { get; set; } = AccessOwnership.SystemOwner;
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
    public List<DocumentEntityLink> EntityLinks { get; init; } = [];
    public long TreeRevision { get; set; }
    public bool SummaryPending { get; set; }
    public string? EmbeddingSignature { get; set; }
    public Guid? SummaryLeaseId { get; set; }
    public DateTimeOffset? SummaryLockedUntilUtc { get; set; }
    public int SummaryAttempts { get; set; }
    public OcrQualityStatus OcrQualityStatus { get; set; } = OcrQualityStatus.NotApplicable;
    public string OcrPipelineMode { get; set; } = "layout_v1";
    public int NeedsReviewPageCount { get; set; }
    public string? OcrQualityIssuesJson { get; set; }
    public long RowVersion { get; set; }
}
