namespace DocMind.Domain.Entities;

public enum DocumentStatus
{
    Processing = 0,
    Indexed = 1,
    Failed = 2
}

public sealed class Notebook
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Title { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class KnowledgeDocument
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid NotebookId { get; set; }
    public required string FileName { get; init; }
    public required string ContentType { get; init; }
    public required string ContentHash { get; init; }
    public long FileSizeBytes { get; init; }
    public DocumentStatus Status { get; set; } = DocumentStatus.Processing;
    public bool IsSelected { get; set; } = true;
    public int ChunkCount { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public List<DocumentChunk> Chunks { get; init; } = [];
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
    public Guid NotebookId { get; init; }
    public StudioArtifactType Type { get; init; }
    public required string Title { get; init; }
    public required string Content { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class Note
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid NotebookId { get; init; }
    public required string Title { get; set; }
    public required string Content { get; set; }
    public bool IsPinnedAsSource { get; set; }
    public Guid? SourceDocumentId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
