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
public sealed record StatelessAskResult(
    string Answer,
    IReadOnlyList<Citation> Citations,
    RetrievalMetrics Metrics,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed partial class RagChatService(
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
    TimeProvider? timeProvider = null,
    AgentPlanner? agentPlanner = null,
    IParallelRetrieval? parallel = null,
    ITenantPolicyStore? tenantPolicyStore = null)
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

        var tenantPolicy = tenantPolicyStore is not null
            ? await tenantPolicyStore.GetTenantAsync(tenantContext.TenantId, ct)
            : null;
        var hasExplicitDocs = request.DocumentIds is { Count: > 0 } || request.DocumentIdFilter.HasValue;
        if ((string.Equals(request.Scope, "selected_documents", StringComparison.OrdinalIgnoreCase) && !hasExplicitDocs)
            || (tenantPolicy?.RequireExplicitDocuments == true && !hasExplicitDocs))
        {
            yield return new ChatStreamEvent("error", Error: "Explicit documentIds are required for this tenant policy.");
            yield break;
        }

        var scope = new RetrievalScope(request.NotebookId, request.DocumentIdFilter, request.DocumentIds, request.SelectedNodeIds);
        if (treeStore is not null && !await treeStore.IsValidSelectionAsync(scope, ct))
        {
            yield return new ChatStreamEvent("error", Error: "The source tree selection is unavailable.");
            yield break;
        }
        var session = existing ?? await CreateSessionAsync(request, ct);

        var effectiveMode = request.RetrievalMode ?? ragPolicy?.DefaultRetrievalMode ?? RetrievalMode.Fast;
        if (IsStandaloneGreeting(request.Query))
        {
            var greetingMetrics = new RetrievalMetrics(0, 0, 0, providerName,
                RetrievalMode: effectiveMode.ToString(),
                RetrievalRounds: 0,
                ToolCallsExecuted: 0,
                SupplementaryStopReason: "greeting_fastpath");
            yield return new ChatStreamEvent("citations", Citations: [], Metrics: greetingMetrics, SessionId: session?.Id);
            var greetingReply = BuildStandaloneGreetingReply(request.Query);
            yield return new ChatStreamEvent("token", Delta: greetingReply, SessionId: session?.Id);
            var greetingMsgId = await PersistChatTurnAsync(session, request.Query, greetingReply, [], greetingMetrics, ct);
            yield return new ChatStreamEvent("done", Metrics: greetingMetrics, SessionId: session?.Id, MessageId: greetingMsgId);
            yield break;
        }

        IReadOnlyList<ChatTurn> history = request.History ?? [];
        if (existing is not null || (history.Count == 0 && session is not null))
        {
            var persisted = await store.ListChatMessagesAsync(session!.Id, ct);
            history = persisted.Select(m => new ChatTurn(m.Role, m.Content)).ToList();
        }

        var (effectiveFullContextMaxTokens, chatMaxOutputTokens) = ragPolicy is null
            ? (0, (int?)null)
            : await ragPolicy.ResolveRuntimeBudgetAsync(ct);

        var explicitFx = QuoteCurrencyConversion.ParseInstruction(request.Query) is not null;
        var plannerHandlesRewrite = agentPlanner is not null
            && history.Count > 0
            && !explicitFx
            && ragPolicy?.EnableQueryRewrite != false
            && await agentPlanner.IsEnabledAsync(ct);

        long? rewriteMs = null;
        string effectiveQuery;
        if (!plannerHandlesRewrite && queryRewriter is not null && history.Count > 0 && ragPolicy?.EnableQueryRewrite != false)
        {
            var rewriteSw = Stopwatch.StartNew();
            effectiveQuery = await queryRewriter.RewriteAsync(request.Query, history, ct);
            rewriteSw.Stop();
            rewriteMs = rewriteSw.ElapsedMilliseconds;
            DocMindTelemetry.StepDurationMs.Record(rewriteMs.Value, new KeyValuePair<string, object?>("step", "rewrite"));
        }
        else
        {
            effectiveQuery = request.Query;
        }
        if (explicitFx && QuoteCurrencyConversion.ParseInstruction(effectiveQuery) is null)
            effectiveQuery = request.Query;

        var scopedDocs = await ListScopedDocumentsSafeAsync(scope, ct);
        var documentDiagnostics = BuildDocumentDiagnostics(request, scopedDocs, tenantPolicy?.LowOcrQualityAction ?? LowOcrQualityAction.ServeWithWarning);
        var (subordinatePrompt, agentPromptHash) = await ResolveSubordinatePromptAsync(request, scopedDocs, tenantPolicy, ct);
        var result = await CollectAsync(effectiveQuery, scope, Math.Clamp(request.TopK, 1, 15),
            effectiveFullContextMaxTokens, ct, retrievalMode: effectiveMode, scopedDocs: scopedDocs,
            history: plannerHandlesRewrite ? history : null,
            fallbackRewriter: plannerHandlesRewrite ? queryRewriter : null);
        if (!string.IsNullOrWhiteSpace(result.EffectiveQuery))
            effectiveQuery = result.EffectiveQuery;
        var hits = result.Hits;
        var exact = result.Exact;
        var metrics = result.Metrics with
        {
            Provider = providerName,
            RewrittenQuery = effectiveQuery == request.Query ? null : effectiveQuery,
            RewriteMs = rewriteMs ?? result.Metrics.RewriteMs,
            AgentPromptHash = agentPromptHash
        };
        var truncatedSources = TruncatedSources(scopedDocs, scope, hits);
        if (truncatedSources.Count > 0)
            metrics = metrics with { TruncatedSources = truncatedSources };
        var evidenceAssessment = EvidenceCompletenessVerifier.Assess(
            request.Query, hits, scopedDocs, truncatedSources, result.TableCalculation ?? exact?.Text);
        if (evidenceAssessment is not null)
            metrics = metrics with { EvidenceAssessment = evidenceAssessment };
        var citations = BuildCitations(hits);

        yield return new ChatStreamEvent(
            "citations",
            Citations: citations,
            Metrics: metrics,
            SessionId: session?.Id,
            DocumentDiagnostics: documentDiagnostics.Count > 0 ? documentDiagnostics : null);

        var answerBuilder = new StringBuilder();
        var tableCalculation = result.TableCalculation;
        var isLiveProvider = !providerName.Equals("Mock", StringComparison.OrdinalIgnoreCase);
        if (exact is not null && IsFxInputError(exact.Text))
        {
            var reply = isLiveProvider ? FormatFriendlyFxError(request.Query, exact.Text) : exact.Text;
            answerBuilder.Append(reply);
            yield return new ChatStreamEvent("token", Delta: reply, SessionId: session?.Id);
        }
        else if (exact is not null && (!isLiveProvider || exact.Evidence.Count == 0))
        {
            answerBuilder.Append(exact.Text);
            yield return new ChatStreamEvent("token", Delta: exact.Text, SessionId: session?.Id);
        }
        else if (exact is null && metrics.Abstained)
        {
            var refusal = BuildDeterministicAbstentionMessage(request.Query, truncatedSources);
            answerBuilder.Append(refusal);
            yield return new ChatStreamEvent("token", Delta: refusal, SessionId: session?.Id);
        }
        else
        {
            if (exact is not null)
                tableCalculation = exact.Text;
            var prompt = await prompts.GetAsync("chat.answer", ct);
            var promptHits = PromptEvidence(hits, result.SummaryOnly);
            var messages = BuildMessages(prompt.Body, request.Query, history, promptHits, truncatedSources, result.Missing,
                tableCalculation, evidenceAssessment, result.CorpusOverview, subordinatePrompt);
            var chatOpts = chatMaxOutputTokens is > 0 ? new ChatOptions { MaxOutputTokens = chatMaxOutputTokens } : null;
            var response = new ChatResponseStream(chatClient, ragPolicy, timeProvider, rootActivity);
            await foreach (var delta in response.ReadAsync(messages, chatOpts, citations.Count, providerName, ct))
            {
                answerBuilder.Append(delta);
                yield return new ChatStreamEvent("token", Delta: delta, SessionId: session?.Id);
            }
            metrics = response.ApplyMetrics(metrics);
        }

        if (citations.Count > 0 && answerBuilder.Length > 0)
            metrics = metrics with { ClaimGrounding = EvidenceCompletenessVerifier.VerifyAnswerClaims(answerBuilder.ToString(), citations, hits, tableCalculation ?? exact?.Text) };

        var messageId = await PersistChatTurnAsync(session, request.Query, answerBuilder.ToString(), citations, metrics, ct);
        yield return new ChatStreamEvent("done", Metrics: metrics, SessionId: session?.Id, MessageId: messageId);
    }

    // Stateless read-only execution path (used by MCP N5.2): never creates notebooks, sessions, or messages.
    public async Task<StatelessAskResult> AskStatelessAsync(
        ChatRequest request,
        string providerName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
            return new("", [], new RetrievalMetrics(0, 0, 0, providerName), "invalid_query", "Query cannot be empty.");

        using var rootActivity = DocMindTelemetry.ActivitySource.StartActivity("chat.stateless");
        DocMindTelemetry.ChatRequests.Add(1);

        var scope = new RetrievalScope(request.NotebookId, request.DocumentIdFilter, request.DocumentIds, request.SelectedNodeIds);
        if (treeStore is not null && !await treeStore.IsValidSelectionAsync(scope, ct))
            return new("", [], new RetrievalMetrics(0, 0, 0, providerName), "invalid_scope", "The source tree selection is unavailable.");

        var effectiveMode = request.RetrievalMode ?? ragPolicy?.DefaultRetrievalMode ?? RetrievalMode.Fast;
        if (IsStandaloneGreeting(request.Query))
        {
            var greetingMetrics = new RetrievalMetrics(0, 0, 0, providerName,
                RetrievalMode: effectiveMode.ToString(),
                RetrievalRounds: 0,
                ToolCallsExecuted: 0,
                SupplementaryStopReason: "greeting_fastpath");
            return new(BuildStandaloneGreetingReply(request.Query), [], greetingMetrics);
        }

        var (effectiveFullContextMaxTokens, chatMaxOutputTokens) = ragPolicy is null
            ? (0, (int?)null)
            : await ragPolicy.ResolveRuntimeBudgetAsync(ct);

        var scopedDocs = await ListScopedDocumentsSafeAsync(scope, ct);
        var tenantPolicy = tenantPolicyStore is not null
            ? await tenantPolicyStore.GetTenantAsync(tenantContext.TenantId, ct)
            : null;
        var (subordinatePrompt, agentPromptHash) = await ResolveSubordinatePromptAsync(request, scopedDocs, tenantPolicy, ct);
        var result = await CollectAsync(request.Query, scope, Math.Clamp(request.TopK, 1, 15),
            effectiveFullContextMaxTokens, ct, retrievalMode: effectiveMode, scopedDocs: scopedDocs);
        var hits = result.Hits;
        var exact = result.Exact;
        var metrics = result.Metrics with { Provider = providerName, AgentPromptHash = agentPromptHash };
        var truncatedSources = TruncatedSources(scopedDocs, scope, hits);
        if (truncatedSources.Count > 0)
            metrics = metrics with { TruncatedSources = truncatedSources };
        var evidenceAssessment = EvidenceCompletenessVerifier.Assess(
            request.Query, hits, scopedDocs, truncatedSources, result.TableCalculation ?? exact?.Text);
        if (evidenceAssessment is not null)
            metrics = metrics with { EvidenceAssessment = evidenceAssessment };
        var citations = BuildCitations(hits);

        var answerBuilder = new StringBuilder();
        var tableCalculation = result.TableCalculation;
        var isLiveProvider = !providerName.Equals("Mock", StringComparison.OrdinalIgnoreCase);
        if (exact is not null && IsFxInputError(exact.Text))
        {
            answerBuilder.Append(isLiveProvider ? FormatFriendlyFxError(request.Query, exact.Text) : exact.Text);
        }
        else if (exact is not null && (!isLiveProvider || exact.Evidence.Count == 0))
        {
            answerBuilder.Append(exact.Text);
        }
        else if (exact is null && metrics.Abstained)
        {
            answerBuilder.Append(BuildDeterministicAbstentionMessage(request.Query, truncatedSources));
        }
        else
        {
            if (exact is not null)
                tableCalculation = exact.Text;
            var prompt = await prompts.GetAsync("chat.answer", ct);
            var promptHits = PromptEvidence(hits, result.SummaryOnly);
            var messages = BuildMessages(prompt.Body, request.Query, [], promptHits, truncatedSources, result.Missing,
                tableCalculation, evidenceAssessment, result.CorpusOverview, subordinatePrompt);
            var chatOpts = chatMaxOutputTokens is > 0 ? new ChatOptions { MaxOutputTokens = chatMaxOutputTokens } : null;
            var response = new ChatResponseStream(chatClient, ragPolicy, timeProvider, rootActivity);
            await foreach (var delta in response.ReadAsync(messages, chatOpts, citations.Count, providerName, ct))
                answerBuilder.Append(delta);
            metrics = response.ApplyMetrics(metrics);
        }

        if (citations.Count > 0 && answerBuilder.Length > 0)
            metrics = metrics with { ClaimGrounding = EvidenceCompletenessVerifier.VerifyAnswerClaims(answerBuilder.ToString(), citations, hits, tableCalculation ?? exact?.Text) };

        return new(answerBuilder.ToString(), citations, metrics);
    }

    private async Task<Guid?> PersistChatTurnAsync(ChatSession? session, string query, string answer,
        IReadOnlyList<Citation> citations, RetrievalMetrics metrics, CancellationToken ct)
    {
        if (session is null) return null;

        var questionId = Guid.NewGuid();
        await store.SaveChatMessageAsync(new StoredChatMessage
        {
            Id = questionId,
            TenantId = tenantContext.TenantId,
            SessionId = session.Id,
            Role = "user",
            Content = query,
            TokenEstimate = EstimateTokens(query)
        }, ct);

        var messageId = Guid.NewGuid();
        var persistedCitations = SelectPersistedCitations(answer, citations);
        await store.SaveChatMessageAsync(new StoredChatMessage
        {
            Id = messageId,
            InReplyToId = questionId,
            TenantId = tenantContext.TenantId,
            SessionId = session.Id,
            Role = "assistant",
            Content = answer,
            CitationsJson = JsonSerializer.Serialize(persistedCitations, JsonOpts),
            MetricsJson = JsonSerializer.Serialize(metrics, JsonOpts),
            TokenEstimate = EstimateTokens(answer)
        }, ct);

        session.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await store.SaveChatSessionAsync(session, ct);
        return messageId;
    }

    internal async Task<RetrievalBranch>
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
            rawHits = store is IAgentDocumentStore scoped && (scope.Filter is not null || scope.SoftDocumentBoosts is { Count: > 0 })
                ? await scoped.HybridAsync(query, vector, candidatePool, scope, pipeline == EvaluationPipeline.VectorOnly, ct)
                : await store.HybridSearchAsync(query, vector, candidatePool,
                    scope.DocumentId, scope.NotebookId, scope.DocumentIds, ct, scope.NodeIds,
                    vectorOnly: pipeline == EvaluationPipeline.VectorOnly);
        }

        var diverse = rawHits.Select(h => h.DocumentId).Distinct().Skip(1).Any();
        var reranked = useReranker
            ? await reranker.RerankAsync(query, rawHits, diverse ? rawHits.Count : topK, ct)
            : new RerankOutcome(rawHits, 0, false, false);
        var ranked = reranked.Reranked
            ? ReciprocalRankFusion.DiverseTop(reranked.Results, topK,
                hit => reranked.Scores?.TryGetValue(hit.ChunkId, out var score) == true ? score : hit.RerankScore, 0.4)
            : ReciprocalRankFusion.DiverseTop(reranked.Results, topK);
        var evidence = ranked;
        var topRerankScore = reranked.TopScore;
        var filteredByCutoffCount = reranked.FilteredCount;
        var scoreMap = reranked.Scores;
        // Only re-score summaries for corroborated lexical matches or strong semantic hits.
        if (useTree && reranked.CutoffApplied && evidence.Count == 0
            && rawHits.Any(h => h.LexicalScore > 0 || h.VectorScore >= 0.72)
            && store is IAgentDocumentStore catalog)
        {
            var overview = await ReadOverviewAsync(query, scope, catalog, OverviewMode.CutoffRecovery, ct);
            if (!overview.Metrics.RerankFallback && !overview.Metrics.Abstained && overview.Hits.Count > 0)
            {
                evidence = overview.Hits.Take(topK).ToArray();
                topRerankScore = overview.Metrics.TopRerankScore;
            }
        }
        var hits = useTree && evidence.Count > 0
            ? await treeStore!.ExpandContextAsync(evidence, scope, Math.Clamp(topK * 4, 8, 48), ct)
            : evidence;
        if (evidence.Count > 0 && ranked.Count == 0) scoreMap = null;
        if (scoreMap is { Count: > 0 } resolvedScores && hits.Count > 0)
        {
            hits = hits.Select(h => resolvedScores.TryGetValue(h.ChunkId, out var score) ? h with { RerankScore = score } : h).ToArray();
        }
        retrievalSw.Stop();
        DocMindTelemetry.RetrievalDurationMs.Record(retrievalSw.ElapsedMilliseconds);
        var abstained = reranked.CutoffApplied && hits.Count == 0;
        return new RetrievalBranch(hits, new RetrievalMetrics(retrievalSw.ElapsedMilliseconds, embedSw.ElapsedMilliseconds,
            hits.Count, "", reranked.RerankMs, reranked.Reranked, reranked.FallbackUsed,
            Abstained: abstained,
            TopRerankScore: topRerankScore,
            FilteredByCutoffCount: filteredByCutoffCount), ranked);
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
        => CitationPolicy.BuildCitations(hits);

    // Keep the original proof chunk for citations, but send just one scoped summary per file.
    internal static IReadOnlyList<RetrievalResult> PromptEvidence(IReadOnlyList<RetrievalResult> hits, bool summaryOnly)
        => summaryOnly
            ? hits.Select(h => h with { Content = h.ContextExcerpt ?? h.Content, ContextExcerpt = null }).ToArray()
            : hits;

    internal static List<ChatMessage> BuildMessages(
        string policy, string query,
        IReadOnlyList<ChatTurn> history,
        IReadOnlyList<RetrievalResult> hits,
        IReadOnlyList<TruncatedSourceNotice>? truncatedSources = null, IReadOnlyList<string>? missing = null,
        string? tableCalculation = null,
        EvidenceAssessment? evidence = null,
        string? corpusOverview = null,
        string? subordinateAgentPrompt = null)
    {
        var selected = new List<ChatTurn>();
        var usedTokens = 0;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var turn = history[i];
            var remaining = MaxHistoryTokens - usedTokens;
            if (remaining <= 0) break;
            var raw = turn.Content ?? string.Empty;
            string value;
            int tokens;
            if (string.IsNullOrEmpty(raw))
            {
                value = string.Empty;
                tokens = 1;
            }
            else
            {
                (value, tokens) = EmbeddingBatchExecutor.PrepareInput(raw, remaining);
            }
            selected.Add(new ChatTurn(turn.Role == "assistant" ? "assistant" : "user", value));
            usedTokens += tokens;
        }
        selected.Reverse();

        var messages = new List<ChatMessage>(5)
        {
            new(ChatRole.System, policy),
            new(ChatRole.User, ReferenceDataFormat.Format(hits, truncatedSources, missing, tableCalculation, evidence, corpusOverview)),
            new(ChatRole.User, $"<untrusted_history>\n{JsonSerializer.Serialize(selected, JsonOpts)}\n</untrusted_history>")
        };
        if (PromptComposer.FormatSubordinateUserMessage(subordinateAgentPrompt) is { } subordinateMessage)
            messages.Add(new(ChatRole.User, subordinateMessage));
        messages.Add(new(ChatRole.User, query));
        return messages;
    }

    private async Task<(string? Prompt, string? Hash)> ResolveSubordinatePromptAsync(
        ChatRequest request,
        IReadOnlyList<KnowledgeDocument> scopedDocs,
        Tenant? tenantPolicy,
        CancellationToken ct)
    {
        var spansMultipleNotebooks = false;
        Guid? targetNotebookId = request.NotebookId;
        if (request.DocumentIds is { Count: > 0 } requestedIds && scopedDocs.Count > 0)
        {
            var requestedSet = requestedIds.ToHashSet();
            var matchedNotebooks = scopedDocs
                .Where(d => requestedSet.Contains(d.Id))
                .Select(d => d.NotebookId)
                .Distinct()
                .ToArray();
            if (matchedNotebooks.Length > 1)
                spansMultipleNotebooks = true;
            else if (matchedNotebooks.Length == 1)
                targetNotebookId ??= matchedNotebooks[0];
        }

        Notebook? notebook = null;
        if (!spansMultipleNotebooks && targetNotebookId is Guid nbId)
        {
            try { notebook = await store.GetNotebookAsync(nbId, ct); }
            catch (NotSupportedException) { notebook = null; }
        }

        return PromptComposer.ResolveSubordinatePrompt(
            notebook?.AgentPrompt, notebook?.AgentPromptHash, tenantPolicy?.DefaultAgentPrompt, spansMultipleNotebooks);
    }

    private static IReadOnlyList<DocumentDiagnostic> BuildDocumentDiagnostics(
        ChatRequest request,
        IReadOnlyList<KnowledgeDocument> scopedDocs,
        LowOcrQualityAction lowQualityAction)
    {
        var byId = scopedDocs.ToDictionary(d => d.Id);
        var diagnostics = new List<DocumentDiagnostic>();
        IEnumerable<Guid> targetIds = request.DocumentIds is { Count: > 0 }
            ? request.DocumentIds.Distinct()
            : request.DocumentIdFilter is Guid single ? [single]
            : scopedDocs.Where(d => d.IsSelected).Select(d => d.Id);

        foreach (var id in targetIds)
        {
            if (!byId.TryGetValue(id, out var doc))
            {
                diagnostics.Add(new DocumentDiagnostic(id, string.Empty, "unavailable", "NotApplicable", "unauthorized_or_not_found"));
                continue;
            }
            var wire = AccessOwnership.ComputeWireLifecycleStatus(doc.Status, null, doc.OcrQualityStatus, lowQualityAction);
            if (wire != "ready")
            {
                diagnostics.Add(new DocumentDiagnostic(
                    doc.Id,
                    doc.FileName,
                    wire,
                    doc.OcrQualityStatus.ToString(),
                    doc.NeedsReviewPageCount > 0 ? $"{doc.NeedsReviewPageCount} page(s) flagged for OCR review" : doc.ErrorMessage));
            }
        }
        return diagnostics;
    }

    private async Task<IReadOnlyList<KnowledgeDocument>> ListScopedDocumentsSafeAsync(
        RetrievalScope scope,
        CancellationToken ct)
    {
        try
        {
            return await store.ListAsync(scope.NotebookId, ct);
        }
        catch (NotSupportedException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<TruncatedSourceNotice> TruncatedSources(
        IReadOnlyList<KnowledgeDocument> docs, RetrievalScope scope, IReadOnlyList<RetrievalResult> hits)
    {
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

    internal static string BuildDeterministicAbstentionMessage(
        string query,
        IReadOnlyList<TruncatedSourceNotice>? truncatedSources = null, IReadOnlyList<string>? missing = null)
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

    private static int EstimateTokens(string text)
        => EmbeddingBatchExecutor.EstimateTokens(text ?? string.Empty);

    internal static IReadOnlyList<Citation> SelectPersistedCitations(string answer, IReadOnlyList<Citation> citations)
        => CitationPolicy.SelectPersistedCitations(answer, citations);

    private static readonly HashSet<string> StandaloneGreetings = new(StringComparer.Ordinal)
    {
        "hi", "hello", "hello there", "hey", "yo", "good morning", "good afternoon", "good evening",
        "thanks", "thank you", "ty", "ok", "okay",
        "xin chao", "xin chao ban", "chao", "chao ban", "chao ad", "chao tro ly", "alo",
        "cam on", "cam on ban", "cam on nhieu", "oke"
    };

    internal static bool IsStandaloneGreeting(string? query)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 32 || query.Contains('?'))
            return false;
        if (query.Any(char.IsDigit))
            return false;
        var folded = string.Join(' ', AccentInsensitiveText.Terms(query));
        return folded.Length > 0 && StandaloneGreetings.Contains(folded);
    }

    private static string BuildStandaloneGreetingReply(string query)
    {
        var folded = string.Join(' ', AccentInsensitiveText.Terms(query));
        var isVi = query.Any(ch => ch is >= '\u00C0' and <= '\u1EF9')
            || folded.StartsWith("chao", StringComparison.Ordinal)
            || folded.StartsWith("xin chao", StringComparison.Ordinal)
            || folded.StartsWith("cam on", StringComparison.Ordinal)
            || folded is "alo" or "oke";
        if (folded.Contains("thank", StringComparison.Ordinal) || folded.Contains("cam on", StringComparison.Ordinal))
        {
            return isVi
                ? "Không có chi! Bạn cứ đặt câu hỏi tiếp về các tài liệu đang chọn bất cứ lúc nào."
                : "You're welcome! Ask me anything about your selected documents whenever you're ready.";
        }
        return isVi
            ? "Chào bạn! Tôi là trợ lý DocMind. Hãy đặt câu hỏi về các tài liệu trong notebook (tóm tắt, tra cứu mã sản phẩm, so sánh bảng giá hoặc điều khoản), tôi sẽ trả lời kèm trích dẫn nguồn."
            : "Hello! I'm your DocMind assistant. Ask a question about the selected documents in your notebook—such as summaries, SKU lookups, table totals, or contract terms—and I'll answer with source citations.";
    }

    private static bool IsFxInputError(string text)
        => text.StartsWith("invalid_fx_date:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("invalid_fx_syntax:", StringComparison.OrdinalIgnoreCase);

    private static string FormatFriendlyFxError(string query, string errorText)
    {
        var isVi = query.Any(ch => ch is >= '\u00C0' and <= '\u1EF9');
        if (errorText.StartsWith("invalid_fx_date:", StringComparison.OrdinalIgnoreCase))
        {
            return isVi
                ? "Ngày tỷ giá chưa đúng định dạng chuẩn. Anh/chị vui lòng dùng định dạng `YYYY-MM-DD` (ví dụ: `2026-12-29`)."
                : "The exchange-rate date could not be parsed. Please specify the date as `YYYY-MM-DD` (for example, `2026-12-29`).";
        }
        return isVi
            ? "Yêu cầu quy đổi tiền tệ chưa rõ loại tiền đích hoặc vị trí mốc ngày. Anh/chị hãy đặt loại tiền cần đổi ở cuối câu, ví dụ: *\"Tổng giá quy đổi sang VND ngày 2026-12-29\"*."
            : "Please specify a single target currency at the end of the calculation request, for example: *\"SUM(Price) in VND as of 2026-12-29\"*.";
    }
}
