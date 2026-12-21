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
    public required string FileName { get; init; }
    public required string ContentType { get; init; }
    public required string ContentHash { get; init; }
    public long FileSizeBytes { get; init; }
    public DocumentStatus Status { get; set; } = DocumentStatus.Processing;
    public int ChunkCount { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public List<DocumentChunk> Chunks { get; init; } = [];
}
