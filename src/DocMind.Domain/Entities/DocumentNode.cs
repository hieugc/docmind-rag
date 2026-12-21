namespace DocMind.Domain.Entities;

public enum DocumentNodeType
{
    Document,
    Chapter,
    Section,
    Sheet,
    XmlElement,
    Table,
    Figure,
    Paragraph,
    Page
}

public sealed record DocumentNode
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid NotebookId { get; init; }
    public required Guid DocumentId { get; init; }
    public Guid? ParentId { get; init; }
    public required string Path { get; init; }
    public required DocumentNodeType NodeType { get; init; }
    public required string Title { get; init; }
    public required int Depth { get; init; }
    public required int OrderIndex { get; init; }
    public string? SummaryText { get; init; }
    public float[]? SummaryEmbedding { get; init; }
    public string? SourceMetaJson { get; init; }
}
