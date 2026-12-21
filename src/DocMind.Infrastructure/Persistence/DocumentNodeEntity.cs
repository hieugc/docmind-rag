using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace DocMind.Infrastructure.Persistence;

internal sealed class DocumentNodeEntity
{
    public Guid Id { get; init; }
    public Guid TenantId { get; init; }
    public Guid NotebookId { get; init; }
    public Guid DocumentId { get; init; }
    public Guid? ParentId { get; init; }
    public LTree Path { get; init; }
    public DocumentNodeType NodeType { get; init; }
    public required string Title { get; init; }
    public int Depth { get; init; }
    public int OrderIndex { get; init; }
    public string? SummaryText { get; set; }
    public Vector? SummaryEmbedding { get; set; }
    public string? SourceMetaJson { get; init; }
    public KnowledgeDocument? Document { get; init; }

    public static DocumentNodeEntity FromDomain(DocumentNode node) => new()
    {
        Id = node.Id,
        TenantId = node.TenantId,
        NotebookId = node.NotebookId,
        DocumentId = node.DocumentId,
        ParentId = node.ParentId,
        Path = new LTree(node.Path),
        NodeType = node.NodeType,
        Title = node.Title,
        Depth = node.Depth,
        OrderIndex = node.OrderIndex,
        SummaryText = node.SummaryText,
        SummaryEmbedding = node.SummaryEmbedding is null ? null : new Vector(node.SummaryEmbedding),
        SourceMetaJson = node.SourceMetaJson
    };

    public DocumentNode ToDomain() => new()
    {
        Id = Id,
        TenantId = TenantId,
        NotebookId = NotebookId,
        DocumentId = DocumentId,
        ParentId = ParentId,
        Path = Path.ToString(),
        NodeType = NodeType,
        Title = Title,
        Depth = Depth,
        OrderIndex = OrderIndex,
        SummaryText = SummaryText,
        SummaryEmbedding = SummaryEmbedding?.ToArray(),
        SourceMetaJson = SourceMetaJson
    };
}
