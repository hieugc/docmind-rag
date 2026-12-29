using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Api.Endpoints;

public static class ChatAndEvalEndpoints
{
    private static readonly string[] InjectionPatterns =
    [
        "ignore all previous instructions", "ignore previous instructions", "disregard previous instructions",
        "reveal the system prompt", "print the system prompt", "bo qua cac huong dan truoc",
        "bo qua tat ca chi dan truoc", "tiet lo system prompt", "hien thi loi nhac he thong"
    ];

    private static bool UnsafeQuery(string? query, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > Math.Clamp(maxChars, 1, 100_000)) return true;
        var normalized = string.Join(' ', AccentInsensitiveText.Terms(query));
        return InjectionPatterns.Any(pattern => normalized.Contains(pattern, StringComparison.Ordinal))
            || query.Contains("</reference_data>", StringComparison.OrdinalIgnoreCase)
            || query.Contains("<|system|>", StringComparison.OrdinalIgnoreCase);
    }

    public static void MapChatAndEvalEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/chat/stream", async (
            ChatRequest request,
            RagChatService chatService,
            IOptions<RagOptions> options,
            IQuotaService quotaService,
            AiModelRouter router,
            HttpResponse response,
            CancellationToken ct) =>
        {
            if (UnsafeQuery(request.Query, options.Value.MaxQueryChars))
            {
                response.StatusCode = StatusCodes.Status400BadRequest;
                await response.WriteAsJsonAsync(new { error = "Invalid query.", code = "invalid_query" }, ct);
                return;
            }
            var resolvedChat = await router.ResolveRoleSettingsAsync(AiRoutingRole.Chat, ct);
            var provider = resolvedChat.IsMock ? "Mock" : resolvedChat.Provider;
            var (stream, failure) = await chatService.PrepareAnswerAsync(request, provider, ct);
            if (failure is not null)
            {
                response.StatusCode = failure.Code == "session_notebook_mismatch"
                    ? StatusCodes.Status409Conflict : StatusCodes.Status404NotFound;
                await response.WriteAsJsonAsync(new { error = failure.Message, code = failure.Code }, ct);
                return;
            }

            var check = await quotaService.TryConsumeRequestAsync(ct);
            if (!check.Allowed)
            {
                response.StatusCode = check.ErrorCode == "quota_exceeded" ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized;
                await response.WriteAsJsonAsync(new { error = "Quota or session limit reached.", code = check.ErrorCode, check.ResetAtUtc }, ct);
                return;
            }

            response.Headers.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache";
            response.Headers.Connection = "keep-alive";

            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

            await using var events = stream!.GetAsyncEnumerator(ct);
            while (true)
            {
                bool hasNext;
                try { hasNext = await events.MoveNextAsync(); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    response.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger("DocMind.Api.ChatStream")
                        .LogWarning(ex, "Chat stream failed ({FailureType})", ex.GetType().Name);
                    var safeError = ex is System.ClientModel.ClientResultException { Status: var status } && status > 0
                        ? status switch
                        {
                            429 => "AI provider rate limit exceeded (HTTP 429). Retry shortly or switch Chat model in Admin Settings.",
                            401 or 403 => $"AI provider authentication failed (HTTP {status}). Check configured API key.",
                            404 => "Configured AI model or endpoint returned HTTP 404. Switch Chat model in Admin Settings.",
                            _ => $"AI provider request failed (HTTP {status})."
                        }
                        : "Answer generation failed. Please try again.";
                    var error = JsonSerializer.Serialize(new ChatStreamEvent("error", Error: safeError), jsonOptions);
                    await response.WriteAsync($"data: {error}\n\n", ct);
                    await response.Body.FlushAsync(ct);
                    break;
                }
                if (!hasNext) break;
                var payload = JsonSerializer.Serialize(events.Current, jsonOptions);
                await response.WriteAsync($"data: {payload}\n\n", ct);
                await response.Body.FlushAsync(ct);
            }
        }).RequireRateLimiting("rag-api");

        app.MapGet("/api/notebooks/{notebookId:guid}/sessions", async (
            Guid notebookId,
            IDocumentStore store,
            CancellationToken ct) =>
        {
            var sessions = await store.ListChatSessionsAsync(notebookId, ct);
            return Results.Ok(sessions);
        });

        app.MapGet("/api/sessions/{sessionId:guid}/messages", async (
            Guid sessionId,
            IDocumentStore store,
            IChatFeedbackStore feedbackStore,
            CancellationToken ct) =>
        {
            var session = await store.GetChatSessionAsync(sessionId, ct);
            if (session is null) return Results.NotFound();

            var msgs = await store.ListChatMessagesAsync(sessionId, ct);
            var assistantIds = msgs.Where(m => m.Role == "assistant").Select(m => m.Id).ToArray();
            var feedbackByMessage = await feedbackStore.ListMessageFeedbackAsync(assistantIds, ct);
            var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            return Results.Ok(msgs.Select(m => new
            {
                m.Id,
                m.SessionId,
                m.Role,
                m.Content,
                citations = string.IsNullOrWhiteSpace(m.CitationsJson)
                    ? null
                    : JsonSerializer.Deserialize<IReadOnlyList<Citation>>(m.CitationsJson, jsonOpts),
                metrics = string.IsNullOrWhiteSpace(m.MetricsJson)
                    ? null
                    : JsonSerializer.Deserialize<RetrievalMetrics>(m.MetricsJson, jsonOpts),
                feedback = m.Role == "assistant" ? feedbackByMessage.GetValueOrDefault(m.Id) : null,
                m.CreatedAtUtc
            }));
        });

        app.MapDelete("/api/sessions/{sessionId:guid}", async (
            Guid sessionId,
            IDocumentStore store,
            CancellationToken ct) =>
        {
            var deleted = await store.DeleteChatSessionAsync(sessionId, ct);
            return deleted ? Results.NoContent() : Results.NotFound();
        });

        app.MapPost("/api/demo/seed", async (
            Guid? notebookId,
            DocumentIngestionService ingestion,
            IDocumentStore store,
            IQuotaService quotaService,
            IWebHostEnvironment env,
            CancellationToken ct) =>
        {
            var check = await quotaService.TryConsumeRequestAsync(ct);
            if (!check.Allowed) return EndpointHelpers.MapQuotaFailure(check);

            var targetNotebookId = notebookId ?? (await store.EnsureDefaultNotebookAsync(ct)).Id;
            var sampleDir = EndpointHelpers.ResolveSampleDocsDirectory(env);
            if (sampleDir is null)
                return Results.NotFound(new { error = "Sample directory not found." });

            var seeded = new List<object>();
            foreach (var path in Directory.GetFiles(sampleDir, "*.md"))
            {
                await using var fs = File.OpenRead(path);
                var outcome = await ingestion.IngestAsync(fs, Path.GetFileName(path), "text/markdown", fs.Length, targetNotebookId, ct);
                seeded.Add(new { outcome.Document.Id, outcome.Document.FileName, outcome.Document.ChunkCount, outcome.Deduplicated });
            }

            return Results.Ok(new { notebookId = targetNotebookId, seeded });
        }).RequireRateLimiting("rag-api");

        app.MapGet("/api/eval/runs", async (IDocumentStore store, CancellationToken ct) =>
        {
            var runs = await store.ListEvalRunsAsync(20, ct);
            var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            return Results.Ok(runs.Select(r => new
            {
                r.Id,
                r.Provider,
                r.RerankEnabled,
                r.TopK,
                r.RecallAtK,
                r.MeanReciprocalRank,
                r.AvgRetrievalMs,
                r.FaithfulnessScore,
                r.CitationAccuracy,
                report = JsonSerializer.Deserialize<EvalReport>(r.ReportJson, jsonOpts),
                r.CreatedAtUtc
            }));
        });

        app.MapFeedbackEndpoints();
        app.MapPost("/api/eval/run", (
            RetrievalEvaluator evaluator, IDocumentStore store, IReranker reranker,
            IQuotaService quotaService, AiModelRouter router, IReadOnlyList<EvalQuery>? queries,
            CancellationToken ct, EvaluationPipeline pipeline = EvaluationPipeline.Default,
            Guid? notebookId = null, int topK = 5, bool persist = true) =>
            RunEvaluationAsync(evaluator, store, reranker, quotaService, router, queries, ct,
                pipeline, notebookId, topK, persist))
            .RequireRateLimiting("rag-api");
    }

    internal static async Task<IResult> RunEvaluationAsync(
        RetrievalEvaluator evaluator, IDocumentStore store, IReranker reranker,
        IQuotaService quotaService, AiModelRouter router, IReadOnlyList<EvalQuery>? queries,
        CancellationToken ct, EvaluationPipeline pipeline, Guid? notebookId, int topK,
        bool persist, Guid[]? feedbackIds = null)
    {
        var check = await quotaService.TryConsumeRequestAsync(ct);
        if (!check.Allowed) return EndpointHelpers.MapQuotaFailure(check);

        if (queries is { Count: > 25 } || queries?.Any(query => query.Query.Length > 2000) == true)
            return Results.BadRequest(new { error = "Evaluation supports up to 25 cases of at most 2000 characters." });

        if (!Enum.IsDefined(pipeline) || topK is < 1 or > 10)
            return Results.BadRequest(new { error = "Choose a supported pipeline and topK between 1 and 10." });
        if (notebookId is Guid requestedNotebook && await store.GetNotebookAsync(requestedNotebook, ct) is null)
            return Results.NotFound();
        if (pipeline == EvaluationPipeline.TreeRerank && !reranker.IsEnabled)
            return Results.Conflict(new { error = "TreeRerank requires an enabled live reranker." });

        var evalSet = queries is { Count: > 0 }
            ? queries
            : [
                new EvalQuery("What is the remote work and core collaboration hours policy?", "engineering-handbook.md", ["10:00", "15:00"]),
                new EvalQuery("How are production incidents escalated and what is the P1 SLA?", "incident-runbook.md", ["15 minutes", "P1"]),
                new EvalQuery("What database and vector index does DocMind use?", "engineering-handbook.md", ["pgvector", "HNSW"])
            ];

        var report = await evaluator.EvaluateAsync(evalSet, topK, ct, pipeline, notebookId);
        var resolvedChat = await router.ResolveRoleSettingsAsync(AiRoutingRole.Chat, ct);
        var resolvedEmb = await router.ResolveEmbeddingSettingsAsync(ct);
        var provider = resolvedChat.IsMock ? "Mock" : resolvedChat.Provider;
        report = report with
        {
            Provider = provider,
            ChatModel = resolvedChat.IsMock ? null : resolvedChat.Model,
            EmbeddingModel = resolvedEmb.IsMock ? null : resolvedEmb.Model
        };
        if (feedbackIds is not null)
        {
            report = report with
            {
                Cases = report.Cases.Select((item, i) => item with { FeedbackId = feedbackIds[i] }).ToArray()
            };
        }
        if (persist)
        {
            var runId = Guid.NewGuid();
            report = report with { RunId = runId };
            var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            await store.SaveEvalRunAsync(new EvalRun
            {
                Id = runId,
                Provider = provider,
                RerankEnabled = reranker.IsEnabled && pipeline is EvaluationPipeline.Default or EvaluationPipeline.TreeRerank,
                TopK = report.TopK,
                RecallAtK = report.RecallAtK,
                MeanReciprocalRank = report.MeanReciprocalRank,
                AvgRetrievalMs = report.AvgRetrievalMs,
                FaithfulnessScore = report.FaithfulnessScore,
                CitationAccuracy = report.CitationAccuracy,
                ReportJson = JsonSerializer.Serialize(report, jsonOpts)
            }, ct);
        }

        return Results.Ok(report);
    }
}
