using DocMind.Domain.Entities;
using Pgvector;

namespace DocMind.Infrastructure.Persistence;

public sealed class DocumentChunkEntity
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid? NodeId { get; set; }
    internal DocumentNodeEntity? Node { get; set; }
    public int ChunkIndex { get; set; }
    public required string Content { get; set; }
    public string? SectionTitle { get; set; }
    public int? PageNumber { get; set; }
    public string? SourceMetaJson { get; set; }
    public int TokenEstimate { get; set; }
    public bool IsOcr { get; set; }
    public double? OcrConfidence { get; set; }
    public bool NeedsReview { get; set; }
    public long RowVersion { get; set; }
    public Vector? Embedding { get; set; }
    public KnowledgeDocument? Document { get; set; }
}
