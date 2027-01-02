using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Abstractions;

public sealed record DocumentBranch(string Key, DocumentNodeType Type, string Title, DocumentSourceMeta? SourceMeta = null);

public sealed record RetrievalScope(
    Guid? NotebookId,
    Guid? DocumentId,
    IReadOnlyList<Guid>? DocumentIds,
    IReadOnlyList<Guid>? NodeIds)
{
    public EvidenceFilter? Filter { get; init; }
    public IReadOnlyDictionary<Guid, double>? SoftDocumentBoosts { get; init; }

    public bool Allows(KnowledgeDocument document)
        => document.Status == DocumentStatus.Indexed && document.IsActive
            && document.OcrQualityStatus != OcrQualityStatus.Rejected
            && (!NotebookId.HasValue || document.NotebookId == NotebookId)
            && (DocumentIds is { Count: > 0 } ? DocumentIds.Contains(document.Id)
                : DocumentId.HasValue ? document.Id == DocumentId : document.IsSelected);
}

public sealed record DocumentTreeSnapshot(
    KnowledgeDocument Document, IReadOnlyList<DocumentNode> Nodes, IReadOnlyList<DocumentChunk> Chunks,
    IReadOnlyList<SpreadsheetSheet>? RebuiltSheets = null);

public sealed record PendingDocumentTree(Guid TenantId, Guid DocumentId, string OwnerUserId = AccessOwnership.SystemOwner);

public sealed record RoutedDocumentScore(Guid DocumentId, double Score);

public interface IDocumentTreeStore
{
    Task<DocumentTreeSnapshot?> GetTreeAsync(Guid documentId, CancellationToken ct = default);
    Task<bool> ReplaceTreeAsync(DocumentTreeSnapshot snapshot, CancellationToken ct = default);
    Task<bool> PublishSummariesAsync(Guid documentId, long revision, IReadOnlyList<DocumentNode> nodes, CancellationToken ct = default);
    Task<IReadOnlyList<PendingDocumentTree>> ListPendingSummariesAsync(CancellationToken ct = default);

    Task<bool> IsValidSelectionAsync(RetrievalScope scope, CancellationToken ct = default);

    Task<IReadOnlyList<RetrievalResult>> ExpandContextAsync(
        IReadOnlyList<RetrievalResult> hits, RetrievalScope scope, int evidenceLimit, CancellationToken ct = default);

    Task<IReadOnlyList<RetrievalResult>> SearchSummariesAsync(
        float[] queryEmbedding, RetrievalScope scope, int topK, CancellationToken ct = default);

    Task<IReadOnlyList<RoutedDocumentScore>> RouteDocumentScoresAsync(
        string query, float[] queryEmbedding, RetrievalScope scope, int maxDocuments = 4, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<RoutedDocumentScore>>([]);
}

public sealed record EvidenceFilter(string? FileName, int? Page, int? Year, int? Quarter, string? Category, string[]? Tags);
public sealed record ScopedSource(Guid Id, string FileName, string? Category = null,
    IReadOnlyList<string>? Tags = null, bool HasTables = false);

public interface IAgentDocumentStore
{
    Task<IReadOnlyList<ScopedSource>> SourcesAsync(RetrievalScope scope, CancellationToken ct);
    Task<IReadOnlyList<ScopedSource>> PlannerSourcesAsync(RetrievalScope scope, CancellationToken ct);
    Task<IReadOnlyList<RetrievalResult>> OverviewAsync(RetrievalScope scope, CancellationToken ct);
    Task<IReadOnlyList<RetrievalResult>> HybridAsync(string query, float[] embedding, int count,
        RetrievalScope scope, bool vectorOnly, CancellationToken ct);
}

public sealed record RetrievalBranch(IReadOnlyList<RetrievalResult> Hits, RetrievalMetrics Metrics,
    IReadOnlyList<RetrievalResult> Ranked);

public interface IParallelRetrieval
{
    Task<RetrievalBranch> SearchAsync(
        string query, RetrievalScope scope, int topK, CancellationToken ct);
}
