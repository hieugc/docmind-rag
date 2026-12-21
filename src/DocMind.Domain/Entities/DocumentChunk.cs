namespace DocMind.Domain.Entities;

public sealed class DocumentChunk
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid DocumentId { get; init; }
    public int ChunkIndex { get; init; }
    public required string Content { get; init; }
    public string? SectionTitle { get; init; }
    public int? PageNumber { get; init; }
    public int TokenEstimate { get; init; }
    public float[]? Embedding { get; set; }
    public KnowledgeDocument? Document { get; init; }
}
