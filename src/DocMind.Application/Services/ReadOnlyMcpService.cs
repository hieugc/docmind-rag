using DocMind.Application.Abstractions;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

/// <summary>
/// Strictly read-only application facade for MCP tools (V4 N5.1 &amp; N5.2).
/// Never creates default notebooks, sessions, or messages, and re-verifies tenant/scope permissions on every call.
/// </summary>
public sealed class ReadOnlyMcpService(
    IDocumentStore store,
    RagChatService chatService,
    IQuotaService quotaService,
    IDocumentTreeStore? treeStore = null,
    IStructuredTableQueryService? tableQuery = null)
{
    public async Task<object> ListNotebooksAsync(CancellationToken ct = default)
    {
        var notebooks = await store.ListNotebooksAsync(ct);
        return new
        {
            notebooks = notebooks.Select(n => new
            {
                n.Id,
                n.Title,
                n.Description,
                n.CreatedAtUtc
            }).ToArray()
        };
    }

    public async Task<object> ListDocumentsAsync(Guid? notebookId = null, CancellationToken ct = default)
    {
        var docs = await store.ListAsync(notebookId, ct);
        return new
        {
            documents = docs.Select(d => new
            {
                d.Id,
                d.NotebookId,
                d.FileName,
                d.ContentType,
                d.FileSizeBytes,
                status = d.Status.ToString(),
                d.IsSelected,
                d.IsActive,
                d.Version,
                d.ChunkCount,
                d.OriginalPageCount,
                d.IndexedPageCount,
                d.CreatedAtUtc
            }).ToArray()
        };
    }

    public async Task<(bool Ok, object Payload, string? ErrorCode)> SearchDocumentsAsync(
        string query,
        Guid? notebookId = null,
        IReadOnlyList<Guid>? documentIds = null,
        IReadOnlyList<Guid>? selectedNodeIds = null,
        int topK = 5,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return (false, new { error = "Query is required." }, "invalid_query");

        var scope = new RetrievalScope(notebookId, null, documentIds, selectedNodeIds);
        if (treeStore is not null && !await treeStore.IsValidSelectionAsync(scope, ct))
            return (false, new { error = "The requested source selection is unavailable." }, "invalid_scope");

        var branch = await chatService.RetrieveAsync(query, scope, Math.Clamp(topK, 1, 15), ct);
        return (true, new
        {
            results = branch.Hits.Select(h => new
            {
                h.ChunkId,
                h.DocumentId,
                h.FileName,
                h.ChunkIndex,
                h.PageNumber,
                h.SectionTitle,
                h.Content,
                h.RrfScore,
                h.RerankScore,
                h.NeedsReview,
                h.SourceMeta
            }).ToArray(),
            metrics = branch.Metrics
        }, null);
    }

    public async Task<object> GetCitationAsync(Guid chunkId, CancellationToken ct = default)
    {
        var citation = await store.GetScopedCitationAsync(chunkId, ct);
        if (citation is null)
            return new { found = false };

        return new
        {
            found = true,
            citation = new
            {
                citation.ChunkId,
                citation.DocumentId,
                citation.FileName,
                citation.ChunkIndex,
                citation.PageNumber,
                citation.SectionTitle,
                citation.Content,
                citation.IsOcr,
                citation.OcrConfidence,
                citation.NeedsReview,
                citation.SourceMeta
            }
        };
    }

    public async Task<(bool Ok, object Payload, string? ErrorCode)> AskDocumentsAsync(
        string query,
        string providerName,
        Guid? notebookId = null,
        IReadOnlyList<Guid>? documentIds = null,
        IReadOnlyList<Guid>? selectedNodeIds = null,
        int topK = 5,
        RetrievalMode? retrievalMode = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return (false, new { error = "Query is required." }, "invalid_query");

        var scope = new RetrievalScope(notebookId, null, documentIds, selectedNodeIds);
        if (treeStore is not null && !await treeStore.IsValidSelectionAsync(scope, ct))
            return (false, new { error = "The requested source selection is unavailable." }, "invalid_scope");

        var quota = await quotaService.TryConsumeRequestAsync(ct);
        if (!quota.Allowed)
            return (false, new { error = "Quota or session limit reached.", code = quota.ErrorCode, quota.ResetAtUtc }, quota.ErrorCode ?? "quota_exceeded");

        var outcome = await chatService.AskStatelessAsync(
            new ChatRequest(query, TopK: Math.Clamp(topK, 1, 15), NotebookId: notebookId,
                DocumentIds: documentIds, SelectedNodeIds: selectedNodeIds, RetrievalMode: retrievalMode),
            providerName,
            ct);

        if (outcome.ErrorCode is not null)
            return (false, new { error = outcome.ErrorMessage, code = outcome.ErrorCode }, outcome.ErrorCode);

        return (true, new
        {
            answer = outcome.Answer,
            citations = outcome.Citations,
            metrics = outcome.Metrics
        }, null);
    }

    public async Task<(bool Ok, object Payload, string? ErrorCode)> QueryTablesAsync(
        string query,
        Guid? notebookId = null,
        IReadOnlyList<Guid>? documentIds = null,
        IReadOnlyList<Guid>? selectedNodeIds = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return (false, new { error = "Query is required." }, "invalid_query");

        var scope = new RetrievalScope(notebookId, null, documentIds, selectedNodeIds);
        if (treeStore is not null && !await treeStore.IsValidSelectionAsync(scope, ct))
            return (false, new { error = "The requested source selection is unavailable." }, "invalid_scope");

        var quota = await quotaService.TryConsumeRequestAsync(ct);
        if (!quota.Allowed)
            return (false, new { error = "Quota or session limit reached.", code = quota.ErrorCode, quota.ResetAtUtc }, quota.ErrorCode ?? "quota_exceeded");

        var answer = tableQuery is null ? null : await tableQuery.TryAnswerAsync(query, scope, ct);
        return (true, new
        {
            matched = answer is not null,
            text = answer?.Text,
            citations = answer is null ? Array.Empty<Citation>() : RagChatService.BuildCitations(answer.Evidence)
        }, null);
    }
}
