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
    EmbeddingPolicy? embeddingPolicy = null,
    TimeProvider? timeProvider = null)
{
    private const int MaxHistoryTokens = 2000;
    private const int MaxStreamStartRateLimitAttempts = 4;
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
        var truncatedSources = await ResolveTruncatedSourcesAsync(scope, hits, ct);
        if (truncatedSources.Count > 0)
            metrics = metrics with { TruncatedSources = truncatedSources };
        var citations = BuildCitations(hits);

        yield return new ChatStreamEvent(
            "citations",
            Citations: citations,
            Metrics: metrics,
            SessionId: session?.Id);

        var answerBuilder = new StringBuilder();
        long? cachedInputTokens = null;
        if (exact is not null)
        {
            answerBuilder.Append(exact.Text);
            yield return new ChatStreamEvent("token", Delta: exact.Text, SessionId: session?.Id);
        }
        else if (metrics.Abstained)
        {
            var refusal = BuildDeterministicAbstentionMessage(request.Query, truncatedSources);
            answerBuilder.Append(refusal);
            yield return new ChatStreamEvent("token", Delta: refusal, SessionId: session?.Id);
        }
        else
        {
            var prompt = await prompts.GetAsync("chat.answer", ct);
            var messages = BuildMessages(prompt.Body, request.Query, history, hits, truncatedSources);
            var chatOpts = chatMaxOutputTokens is > 0 ? new ChatOptions { MaxOutputTokens = chatMaxOutputTokens } : null;
            var citationFilter = new StreamingCitationFilter(citations.Count);
            await using var streamState = await OpenStreamWithRateLimitRetryAsync(messages, chatOpts, ct);
            if (streamState.HasFirst)
            {
                var hasNext = true;
                while (hasNext)
                {
                    var update = streamState.Enumerator.Current;
                    foreach (var usage in update.Contents.OfType<UsageContent>())
                    {
                        if (usage.Details.CachedInputTokenCount is long cached && cached > 0)
                        {
                            cachedInputTokens = (cachedInputTokens ?? 0) + cached;
                            rootActivity?.SetTag("gen_ai.usage.cached_input_tokens", cachedInputTokens.Value);
                        }
                    }
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        var safeDelta = citationFilter.Process(update.Text);
                        if (safeDelta.Length > 0)
                        {
                            answerBuilder.Append(safeDelta);
                            yield return new ChatStreamEvent("token", Delta: safeDelta, SessionId: session?.Id);
                        }
                    }
                    hasNext = await streamState.Enumerator.MoveNextAsync();
                }
            }
            var tailDelta = citationFilter.Flush();
            if (tailDelta.Length > 0)
            {
                answerBuilder.Append(tailDelta);
                yield return new ChatStreamEvent("token", Delta: tailDelta, SessionId: session?.Id);
            }
            if (cachedInputTokens.HasValue)
                metrics = metrics with { CachedInputTokens = cachedInputTokens };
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

        var diverse = rawHits.Select(h => h.DocumentId).Distinct().Skip(1).Any();
        var reranked = useReranker
            ? await reranker.RerankAsync(query, rawHits, diverse ? rawHits.Count : topK, ct)
            : new RerankOutcome(rawHits, 0, false, false);
        reranked = reranked with { Results = ReciprocalRankFusion.DiverseTop(reranked.Results, topK) };
        var evidence = reranked.Results;
        var topRerankScore = reranked.TopScore;
        var filteredByCutoffCount = reranked.FilteredCount;
        var scoreMap = reranked.Scores;
        var cutoffAbstained = reranked.CutoffApplied && evidence.Count == 0;
        if (useTree && IsBroadQuery(query))
        {
            using var summaryActivity = DocMindTelemetry.ActivitySource.StartActivity("retrieval.tree_summaries");
            var summaries = await treeStore!.SearchSummariesAsync(vector, scope, Math.Min(topK, 2), ct);
            if (summaries.Count > 0)
            {
                if (!cutoffAbstained)
                {
                    evidence = MergeSummaries(evidence, summaries);
                }
                else if (useReranker)
                {
                    // Broad queries still validate tree summaries against the reranker cutoff so
                    // out-of-scope broad traps cannot bypass hard deterministic abstention.
                    var scoredInputs = summaries
                        .Select(s => string.IsNullOrWhiteSpace(s.ContextExcerpt) ? s : s with { Content = s.ContextExcerpt })
                        .ToArray();
                    var summaryOutcome = await reranker.RerankAsync(query, scoredInputs, Math.Min(topK, 2), ct);
                    if (summaryOutcome.TopScore.HasValue)
                    {
                        topRerankScore = topRerankScore.HasValue
                            ? Math.Max(topRerankScore.Value, summaryOutcome.TopScore.Value)
                            : summaryOutcome.TopScore;
                    }
                    filteredByCutoffCount += summaryOutcome.FilteredCount;
                    if (!summaryOutcome.CutoffApplied || summaryOutcome.Results.Count > 0)
                    {
                        var byChunkId = summaries.ToDictionary(s => s.ChunkId);
                        evidence = summaryOutcome.Results
                            .Select(r => byChunkId.GetValueOrDefault(r.ChunkId, r))
                            .ToArray();
                        if (summaryOutcome.Scores is { Count: > 0 })
                        {
                            var mergedScores = new Dictionary<Guid, double>(scoreMap ?? new Dictionary<Guid, double>());
                            foreach (var pair in summaryOutcome.Scores)
                                mergedScores[pair.Key] = pair.Value;
                            scoreMap = mergedScores;
                        }
                    }
                }
            }
        }

        var hits = useTree && evidence.Count > 0
            ? await treeStore!.ExpandContextAsync(evidence, scope, Math.Clamp(topK * 4, 8, 48), ct)
            : evidence;
        if (scoreMap is { Count: > 0 } resolvedScores && hits.Count > 0)
        {
            hits = hits.Select(h => resolvedScores.TryGetValue(h.ChunkId, out var score) ? h with { RerankScore = score } : h).ToArray();
        }
        retrievalSw.Stop();
        DocMindTelemetry.RetrievalDurationMs.Record(retrievalSw.ElapsedMilliseconds);
        var abstained = reranked.CutoffApplied && hits.Count == 0;
        return (hits, new RetrievalMetrics(retrievalSw.ElapsedMilliseconds, embedSw.ElapsedMilliseconds,
            hits.Count, "", reranked.RerankMs, reranked.Reranked, reranked.FallbackUsed,
            Abstained: abstained,
            TopRerankScore: topRerankScore,
            FilteredByCutoffCount: filteredByCutoffCount), reranked.Results);
    }

    private static IReadOnlyList<RetrievalResult> MergeSummaries(
        IReadOnlyList<RetrievalResult> evidence,
        IReadOnlyList<RetrievalResult> summaries)
    {
        var merged = evidence.ToList();
        foreach (var summary in summaries)
        {
            var index = merged.FindIndex(hit => hit.ChunkId == summary.ChunkId);
            if (index < 0) merged.Add(summary);
            else merged[index] = merged[index] with { ContextExcerpt = summary.ContextExcerpt };
        }
        return merged;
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
        IReadOnlyList<RetrievalResult> hits,
        IReadOnlyList<TruncatedSourceNotice>? truncatedSources = null)
    {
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
            new(ChatRole.User, ReferenceDataFormat.Format(hits, truncatedSources)),
            new(ChatRole.User, $"<untrusted_history>\n{JsonSerializer.Serialize(selected, JsonOpts)}\n</untrusted_history>"),
            new(ChatRole.User, query)
        ];
    }

    private async Task<IReadOnlyList<TruncatedSourceNotice>> ResolveTruncatedSourcesAsync(
        RetrievalScope scope,
        IReadOnlyList<RetrievalResult> hits,
        CancellationToken ct)
    {
        IReadOnlyList<KnowledgeDocument> docs;
        try
        {
            docs = await store.ListAsync(scope.NotebookId, ct);
        }
        catch (NotSupportedException)
        {
            return [];
        }

        if (docs.Count == 0) return [];
        var scopedIds = hits.Select(h => h.DocumentId)
            .Concat(scope.DocumentIds ?? [])
            .Concat(scope.DocumentId is Guid f ? [f] : [])
            .ToHashSet();

        return docs
            .Where(d => d.OriginalPageCount is int orig && d.IndexedPageCount is int idx && orig > idx
                && (scopedIds.Count == 0 || scopedIds.Contains(d.Id)))
            .Select(d => new TruncatedSourceNotice(d.Id, d.FileName, d.IndexedPageCount!.Value, d.OriginalPageCount!.Value))
            .ToArray();
    }

    private static string BuildDeterministicAbstentionMessage(
        string query,
        IReadOnlyList<TruncatedSourceNotice>? truncatedSources = null)
    {
        var isVi = query.Any(ch => ch is >= '\u00C0' and <= '\u1EF9');
        var baseMsg = isVi
            ? "Không tìm thấy bằng chứng đủ liên quan trong các nguồn đang chọn. Hãy thử mở rộng phạm vi tài liệu hoặc diễn đạt lại câu hỏi."
            : "I could not find relevant information with sufficient confidence in the selected sources. Try broadening your selected documents or rephrasing your question.";
        if (truncatedSources is not { Count: > 0 })
            return baseMsg;

        var summary = string.Join(", ", truncatedSources.Select(s => $"{s.FileName} (1–{s.IndexedPageCount}/{s.OriginalPageCount})"));
        return isVi
            ? $"{baseMsg}\n\nLưu ý bản demo: một số tài liệu chỉ mới được OCR giới hạn trang đầu ({summary}), thông tin ở các trang sau chưa được index."
            : $"{baseMsg}\n\nDemo limit note: some sources were only indexed up to page limits ({summary}), so later pages were omitted.";
    }

    private sealed class PendingStreamState(
        IAsyncEnumerator<ChatResponseUpdate> enumerator,
        bool hasFirst) : IAsyncDisposable
    {
        public IAsyncEnumerator<ChatResponseUpdate> Enumerator => enumerator;
        public bool HasFirst => hasFirst;
        public ValueTask DisposeAsync() => enumerator.DisposeAsync();
    }

    private async Task<PendingStreamState> OpenStreamWithRateLimitRetryAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? chatOpts,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var enumerator = chatClient.GetStreamingResponseAsync(messages, chatOpts, cancellationToken: ct)
                .GetAsyncEnumerator(ct);
            try
            {
                var hasFirst = await enumerator.MoveNextAsync();
                return new PendingStreamState(enumerator, hasFirst);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && attempt < MaxStreamStartRateLimitAttempts
                && RetryPolicy.IsRateLimitedOrOverloaded(ex))
            {
                await enumerator.DisposeAsync();
                await RetryPolicy.DelayRateLimitAsync(ex, attempt, timeProvider, ct);
            }
            catch
            {
                await enumerator.DisposeAsync();
                throw;
            }
        }
    }

    private static bool IsBroadQuery(string query)
    {
        return new[] { "summarize", "summarise", "summary", "overview", "compare", "comparison", "tóm tắt", "so sánh", "tổng quan" }
            .Any(term => query.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static int EstimateTokens(string text)
        => Math.Max(1, (text?.Length ?? 0) / 4);
}
