using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed record ChatSessionFailure(string Code, string Message);

public sealed class RagChatService(
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IChatClient chatClient,
    IDocumentStore store,
    IReranker reranker,
    ITenantContext tenantContext,
    PromptSession prompts,
    IDocumentTreeStore? treeStore = null,
    IQueryRewriter? queryRewriter = null,
    IStructuredTableQueryService? tableQuery = null,
    RagContextPolicy? ragPolicy = null,
    EmbeddingPolicy? embeddingPolicy = null)
{
    private const int MaxHistoryTokens = 2000;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async IAsyncEnumerable<ChatStreamEvent> StreamAnswerAsync(
        ChatRequest request,
        string providerName,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var (stream, failure) = await PrepareAnswerAsync(request, providerName, ct);
        if (failure is not null)
        {
            yield return new ChatStreamEvent("error", Error: failure.Message);
            yield break;
        }
        await foreach (var item in stream!) yield return item;
    }

    // Only the tenant-filtered session lookup runs before quota. Enumeration starts the work.
    public async Task<(IAsyncEnumerable<ChatStreamEvent>? Stream, ChatSessionFailure? Failure)> PrepareAnswerAsync(
        ChatRequest request, string providerName, CancellationToken ct)
    {
        ChatSession? session = null;
        if (request.SessionId is Guid id)
        {
            session = await store.GetChatSessionAsync(id, ct);
            if (session is null)
                return (null, new("session_unavailable", "This chat is unavailable. Start a new chat."));
            if (request.NotebookId is Guid notebook && notebook != session.NotebookId)
                return (null, new("session_notebook_mismatch",
                    "This chat belongs to a different notebook. Reopen it there or start a new chat."));
            request = request with { NotebookId = session.NotebookId };
        }
        return (StreamPreparedAsync(request, providerName, session, ct), null);
    }

    private async IAsyncEnumerable<ChatStreamEvent> StreamPreparedAsync(
        ChatRequest request, string providerName, ChatSession? existing,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            yield return new ChatStreamEvent("error", Error: "Query cannot be empty.");
            yield break;
        }

        using var rootActivity = DocMindTelemetry.ActivitySource.StartActivity("chat.stream");
        DocMindTelemetry.ChatRequests.Add(1);

        var scope = new RetrievalScope(request.NotebookId, request.DocumentIdFilter, request.DocumentIds, request.SelectedNodeIds);
        if (treeStore is not null && !await treeStore.IsValidSelectionAsync(scope, ct))
        {
            yield return new ChatStreamEvent("error", Error: "The source tree selection is unavailable.");
            yield break;
        }
        var session = existing ?? await CreateSessionAsync(request, ct);

        IReadOnlyList<ChatTurn> history = request.History ?? [];
        if (history.Count == 0 && session is not null)
        {
            var persisted = await store.ListChatMessagesAsync(session.Id, ct);
            history = persisted.Select(m => new ChatTurn(m.Role, m.Content)).ToList();
        }

        var (effectiveFullContextMaxTokens, chatMaxOutputTokens) = ragPolicy is null
            ? (0, (int?)null)
            : await ragPolicy.ResolveRuntimeBudgetAsync(ct);

        var effectiveQuery = queryRewriter is not null && history.Count > 0 && ragPolicy?.EnableQueryRewrite != false
            ? await queryRewriter.RewriteAsync(request.Query, history, ct)
            : request.Query;

        var retrievalSw = Stopwatch.StartNew();
        var exact = tableQuery is null ? null : await tableQuery.TryAnswerAsync(effectiveQuery, scope, ct);
        IReadOnlyList<RetrievalResult> hits;
        RetrievalMetrics metrics;
        var rewrittenQuery = effectiveQuery == request.Query ? null : effectiveQuery;
        if (exact is not null)
        {
            hits = exact.Evidence;
            metrics = new RetrievalMetrics(retrievalSw.ElapsedMilliseconds, 0, hits.Count, providerName,
                RewrittenQuery: rewrittenQuery);
        }
        else if (effectiveFullContextMaxTokens > 0
            && await (store.TryGetScopedFullContextAsync(scope, effectiveFullContextMaxTokens, ct)
                ?? Task.FromResult<IReadOnlyList<RetrievalResult>?>(null)) is { } fullHits)
        {
            hits = fullHits;
            metrics = new RetrievalMetrics(retrievalSw.ElapsedMilliseconds, 0, hits.Count, providerName,
                RewrittenQuery: rewrittenQuery, FullContextUsed: true);
        }
        else
        {
            var retrieved = await RetrieveAsync(effectiveQuery, scope, Math.Clamp(request.TopK, 1, 15), ct);
            hits = retrieved.Hits;
            metrics = retrieved.Metrics with { Provider = providerName, RewrittenQuery = rewrittenQuery };
        }
        var citations = BuildCitations(hits);

        yield return new ChatStreamEvent(
            "citations",
            Citations: citations,
            Metrics: metrics,
            SessionId: session?.Id);

        var answerBuilder = new StringBuilder();
        if (exact is not null)
        {
            answerBuilder.Append(exact.Text);
            yield return new ChatStreamEvent("token", Delta: exact.Text, SessionId: session?.Id);
        }
        else
        {
            var prompt = await prompts.GetAsync("chat.answer", ct);
            var messages = BuildMessages(prompt.Body, request.Query, history, hits);
            var chatOpts = chatMaxOutputTokens is > 0 ? new ChatOptions { MaxOutputTokens = chatMaxOutputTokens } : null;
            await foreach (var update in chatClient.GetStreamingResponseAsync(messages, chatOpts, cancellationToken: ct))
            {
                if (!string.IsNullOrEmpty(update.Text))
                {
                    answerBuilder.Append(update.Text);
                    yield return new ChatStreamEvent("token", Delta: update.Text, SessionId: session?.Id);
                }
            }
        }

        if (session is not null)
        {
            await store.SaveChatMessageAsync(new StoredChatMessage
            {
                TenantId = tenantContext.TenantId,
                SessionId = session.Id,
                Role = "user",
                Content = request.Query,
                TokenEstimate = EstimateTokens(request.Query)
            }, ct);

            var fullAnswer = answerBuilder.ToString();
            await store.SaveChatMessageAsync(new StoredChatMessage
            {
                TenantId = tenantContext.TenantId,
                SessionId = session.Id,
                Role = "assistant",
                Content = fullAnswer,
                CitationsJson = JsonSerializer.Serialize(citations, JsonOpts),
                MetricsJson = JsonSerializer.Serialize(metrics, JsonOpts),
                TokenEstimate = EstimateTokens(fullAnswer)
            }, ct);

            session.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await store.SaveChatSessionAsync(session, ct);
        }

        yield return new ChatStreamEvent("done", SessionId: session?.Id);
    }

    internal async Task<(IReadOnlyList<RetrievalResult> Hits, RetrievalMetrics Metrics, IReadOnlyList<RetrievalResult> Ranked)>
        RetrieveAsync(string query, RetrievalScope scope, int topK, CancellationToken ct,
            EvaluationPipeline pipeline = EvaluationPipeline.Default)
    {
        var embedSw = Stopwatch.StartNew();
        float[] vector;
        using (DocMindTelemetry.ActivitySource.StartActivity("retrieval.embed"))
            vector = await EmbeddingBatchExecutor.GenerateSingleAsync(embeddingGenerator, query, embeddingPolicy, ct);
        embedSw.Stop();

        var useTree = treeStore is not null && pipeline is EvaluationPipeline.Default or EvaluationPipeline.TreeRerank;
        var useReranker = reranker.IsEnabled && pipeline is EvaluationPipeline.Default or EvaluationPipeline.TreeRerank;
        var candidatePool = useReranker ? Math.Max(topK * 4, 20) : topK;
        var retrievalSw = Stopwatch.StartNew();
        IReadOnlyList<RetrievalResult> rawHits;
        using (DocMindTelemetry.ActivitySource.StartActivity("retrieval.hybrid_rrf"))
        {
            rawHits = await store.HybridSearchAsync(query, vector, candidatePool,
                scope.DocumentId, scope.NotebookId, scope.DocumentIds, ct, scope.NodeIds,
                vectorOnly: pipeline == EvaluationPipeline.VectorOnly);
        }

        var reranked = useReranker
            ? await reranker.RerankAsync(query, rawHits, topK, ct)
            : new RerankOutcome(rawHits.Take(topK).ToArray(), 0, false, false);
        var evidence = reranked.Results;
        if (useTree && IsBroadQuery(query))
        {
            using var summaryActivity = DocMindTelemetry.ActivitySource.StartActivity("retrieval.tree_summaries");
            var summaries = await treeStore!.SearchSummariesAsync(vector, scope, Math.Min(topK, 2), ct);
            if (summaries.Count > 0)
            {
                var merged = evidence.ToList();
                foreach (var summary in summaries)
                {
                    var index = merged.FindIndex(hit => hit.ChunkId == summary.ChunkId);
                    if (index < 0) merged.Add(summary);
                    else merged[index] = merged[index] with { ContextExcerpt = summary.ContextExcerpt };
                }

                evidence = merged;
            }
        }

        var hits = useTree
            ? await treeStore!.ExpandContextAsync(evidence, scope, Math.Min(topK, 4), ct)
            : evidence;
        retrievalSw.Stop();
        DocMindTelemetry.RetrievalDurationMs.Record(retrievalSw.ElapsedMilliseconds);
        return (hits, new RetrievalMetrics(retrievalSw.ElapsedMilliseconds, embedSw.ElapsedMilliseconds,
            hits.Count, "", reranked.RerankMs, reranked.Reranked, reranked.FallbackUsed), reranked.Results);
    }

    private async Task<ChatSession> CreateSessionAsync(ChatRequest request, CancellationToken ct)
    {
        var notebookId = request.NotebookId ?? (await store.EnsureDefaultNotebookAsync(ct)).Id;
        var title = request.Query.Trim();
        if (title.Length > 60) title = title[..60] + "...";

        var created = new ChatSession
        {
            TenantId = tenantContext.TenantId,
            NotebookId = notebookId,
            Title = title
        };
        await store.SaveChatSessionAsync(created, ct);
        return created;
    }

    public static IReadOnlyList<Citation> BuildCitations(IReadOnlyList<RetrievalResult> hits)
    {
        return hits
            .Select((h, idx) => new Citation(
                Index: idx + 1,
                ChunkId: h.ChunkId,
                DocumentId: h.DocumentId,
                FileName: h.FileName,
                PageNumber: h.PageNumber,
                SectionTitle: h.SectionTitle,
                Snippet: h.Content.Length > 280 ? h.Content[..280] + "..." : h.Content,
                Score: h.RrfScore,
                IsOcr: h.IsOcr,
                OcrConfidence: h.OcrConfidence,
                NeedsReview: h.NeedsReview,
                SourceMeta: h.SourceMeta))
            .ToList();
    }

    internal static List<ChatMessage> BuildMessages(
        string policy, string query,
        IReadOnlyList<ChatTurn> history,
        IReadOnlyList<RetrievalResult> hits)
    {
        var evidence = hits.Select((hit, index) => new
        {
            index = index + 1,
            hit.FileName,
            hit.PageNumber,
            hit.SectionTitle,
            hit.Breadcrumb,
            hit.NeedsReview,
            hit.Content,
            hit.ContextExcerpt
        });
        var selected = new List<ChatTurn>();
        var usedTokens = 0;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var turn = history[i];
            var remaining = MaxHistoryTokens - usedTokens;
            if (remaining == 0) break;
            var value = DocumentTreeBuilder.Truncate(turn.Content ?? "", remaining * 4);
            selected.Add(new ChatTurn(turn.Role == "assistant" ? "assistant" : "user", value));
            usedTokens += EstimateTokens(value);
        }
        selected.Reverse();

        return
        [
            new(ChatRole.System, policy),
            new(ChatRole.User, $"<untrusted_history>\n{JsonSerializer.Serialize(selected, JsonOpts)}\n</untrusted_history>"),
            new(ChatRole.User, $"<reference_data>\n{JsonSerializer.Serialize(evidence, JsonOpts)}\n</reference_data>"),
            new(ChatRole.User, query)
        ];
    }

    private static bool IsBroadQuery(string query)
    {
        return new[] { "summarize", "summarise", "summary", "overview", "compare", "comparison", "tóm tắt", "so sánh", "tổng quan" }
            .Any(term => query.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static int EstimateTokens(string text)
        => Math.Max(1, (text?.Length ?? 0) / 4);
}
