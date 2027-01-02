namespace DocMind.Domain.Entities;

public sealed class DocumentChunk
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid DocumentId { get; init; }
    public int ChunkIndex { get; init; }
    public Guid? NodeId { get; set; }
    public required string Content { get; set; }
    public string? SectionTitle { get; init; }
    public int? PageNumber { get; init; }
    public string? SourceMetaJson { get; set; }
    public int TokenEstimate { get; set; }
    public bool IsOcr { get; set; }
    public double? OcrConfidence { get; set; }
    public bool NeedsReview { get; set; }
    public long RowVersion { get; set; }
    public float[]? Embedding { get; set; }
    public KnowledgeDocument? Document { get; init; }
}
