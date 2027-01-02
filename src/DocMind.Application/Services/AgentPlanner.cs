using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using DocMind.Application.Abstractions;

namespace DocMind.Application.Services;

public sealed record AgentStep(string Tool, string? Query = null, string[]? Queries = null,
    string? FileName = null, int? Page = null, int? Year = null, int? Quarter = null,
    string? Category = null, string[]? Tags = null, bool RequireCoverage = false);

public sealed record AgentPlan(IReadOnlyList<AgentStep> Steps, bool RequireCoverage = false);

public sealed class AgentPlanner(IChatClient client, PromptSession prompts,
    Func<CancellationToken, ValueTask<bool>>? enabled = null,
    ILogger<AgentPlanner>? logger = null)
{
    private const int MaxSearchQueriesPerStep = 6;
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly AITool[] Tools =
    [
        AIFunctionFactory.Create((string query, string? fileName = null) =>
            new AgentStep("query_tables", query, FileName: fileName), "query_tables", "Exact flat-table calculation"),
        AIFunctionFactory.Create((string[] queries, string? fileName = null, int? page = null, int? year = null,
            int? quarter = null, string? category = null, string[]? tags = null, bool requireCoverage = false) =>
            new AgentStep("search_documents", null, queries, fileName, page, year, quarter, category, tags, requireCoverage),
            "search_documents", "Find scoped passages for up to six independent questions or SKU/item identifiers"),
        AIFunctionFactory.Create((string? fileName = null) => new AgentStep("get_document_overview", FileName: fileName),
            "get_document_overview", "Read source summaries")
    ];

    public async Task<IReadOnlyList<AgentStep>> PlanAsync(string query, CancellationToken ct)
        => (await PlanCoreAsync(new { query }, ct)).Steps;

    public Task<AgentPlan> PlanAsync(string query, IReadOnlyList<ScopedSource> sources, CancellationToken ct)
        => PlanCoreAsync(new { query, sources = sources.Take(20) }, ct);

    public ValueTask<bool> IsEnabledAsync(CancellationToken ct)
        => enabled is null ? ValueTask.FromResult(true) : enabled(ct);

    private async Task<AgentPlan> PlanCoreAsync(object input, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var response = await RequestAsync("agent.planner", input, tools: attempt == 0,
                jsonRetryHint: attempt > 0, ct);
            if (response is null) return new([]);

            if (TryParsePlanResponse(response, out var parsedPlan))
                return parsedPlan;

            // Only retry once when native tool calls were absent and raw text failed JSON parsing.
            var hasNativeCalls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any();
            if (hasNativeCalls || string.IsNullOrWhiteSpace(response.Text))
                return new([]);
        }
        return new([]);
    }

    private static bool TryParsePlanResponse(ChatResponse response, out AgentPlan parsedPlan)
    {
        parsedPlan = new([]);
        try
        {
            var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Take(3).ToArray();
            var steps = new List<AgentStep>();
            var requireCoverage = false;
            foreach (var call in calls)
            {
                if (!Tools.Any(tool => tool.Name == call.Name)) continue;
                var args = JsonSerializer.SerializeToElement(call.Arguments ?? new Dictionary<string, object?>(), Json);
                if (args.Deserialize<AgentStep>(Json) is { } step) steps.Add(step with { Tool = call.Name });
            }
            if (calls.Length == 0)
            {
                var text = LlmJsonExtractor.TryExtractObject(response.Text);
                if (text is null) return false;
                var plan = JsonSerializer.Deserialize<Plan>(text, Json);
                requireCoverage = plan?.RequireCoverage == true;
                if (plan?.Steps is { } items) steps.AddRange(items.Take(3));
            }
            var valid = steps.Where(s => s is not null && Tools.Any(tool => tool.Name == s.Tool)
                    && s.Query is not { Length: > 4000 } && s.Queries is not { Length: > MaxSearchQueriesPerStep }
                    && s.Queries?.Any(q => string.IsNullOrWhiteSpace(q) || q.Length > 4000) != true
                    && s.FileName is not { Length: > 255 } && s.Page is not < 1 && s.Year is not (< 1000 or > 9999)
                    && s.Quarter is not (< 1 or > 4) && s.Category is not { Length: > 128 }
                    && s.Tags is not { Length: > 8 } && s.Tags?.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 128) != true)
                .ToArray();
            var distinctRetrievals = valid.Where(s => s.Tool != "query_tables")
                .Select(s => new { s.Tool, s.Query, s.FileName, s.Page, s.Year, s.Quarter, s.Category,
                    Queries = string.Join('\n', s.Queries ?? []), Tags = string.Join('\n', s.Tags ?? []) })
                .Distinct().Count();
            parsedPlan = new(valid, requireCoverage || distinctRetrievals >= 2
                || valid.Any(s => s.RequireCoverage || s.Tool == "get_document_overview"));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task<string?> RewriteAsync(string query, string[] missing, CancellationToken ct)
    {
        var response = await RequestAsync("retrieval.crag_rewrite", new { query, missing }, tools: false, jsonRetryHint: false, ct);
        if (response is null || LlmJsonExtractor.TryExtractObject(response.Text) is not { } text) return null;
        try
        {
            var rewritten = JsonSerializer.Deserialize<Rewrite>(text, Json)?.Query?.Trim();
            return rewritten is { Length: > 0 and <= 4000 } ? rewritten : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<ChatResponse?> RequestAsync(string task, object input, bool tools, bool jsonRetryHint, CancellationToken ct)
    {
        if (enabled is not null && !await enabled(ct)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var sw = Stopwatch.StartNew();
        using var stepScope = AiStepTelemetryScope.Push(task);
        try
        {
            var prompt = await prompts.GetAsync(task, timeout.Token);
            var systemBody = jsonRetryHint
                ? prompt.Body + "\nReturn strictly valid JSON with a \"steps\" array and no surrounding prose."
                : prompt.Body;
            var chatOptions = new ChatOptions
            {
                Tools = tools ? [.. Tools] : null,
                MaxOutputTokens = tools ? 1024 : (jsonRetryHint ? 1024 : 512),
                ResponseFormat = jsonRetryHint ? ChatResponseFormat.Json : null
            };
            var response = await client.GetResponseAsync([
                new ChatMessage(ChatRole.System, systemBody),
                new ChatMessage(ChatRole.User, JsonSerializer.Serialize(input, Json))
            ], chatOptions, timeout.Token);
            DocMindTelemetry.StepDurationMs.Record(sw.ElapsedMilliseconds, new KeyValuePair<string, object?>("step", task));
            return response;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var reason = ex is OperationCanceledException or TimeoutException ? "timeout" : ex.GetType().Name;
            DocMindTelemetry.PlannerFallback.Add(
                1,
                new KeyValuePair<string, object?>("reason", reason),
                new KeyValuePair<string, object?>("task", task));
            logger?.LogWarning("AgentPlanner {Task} fallback triggered (reason={Reason}, elapsedMs={ElapsedMs})",
                task, reason, sw.ElapsedMilliseconds);
            return null;
        }
    }

    private sealed record Plan(AgentStep[]? Steps, bool RequireCoverage = false);
    private sealed record Rewrite(string? Query);
}
