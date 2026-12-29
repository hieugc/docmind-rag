using System.Text.Json;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed record AgentStep(string Tool, string? Query = null, string[]? Queries = null,
    string? FileName = null, int? Page = null, int? Year = null, int? Quarter = null,
    string? Category = null, string[]? Tags = null);

public sealed class AgentPlanner(IChatClient client, PromptSession prompts,
    Func<CancellationToken, ValueTask<bool>>? enabled = null)
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly AITool[] Tools =
    [
        AIFunctionFactory.Create((string query, string? fileName = null) =>
            new AgentStep("query_tables", query, FileName: fileName), "query_tables", "Exact flat-table calculation"),
        AIFunctionFactory.Create((string[] queries, string? fileName = null, int? page = null, int? year = null,
            int? quarter = null, string? category = null, string[]? tags = null) =>
            new AgentStep("search_documents", null, queries, fileName, page, year, quarter, category, tags),
            "search_documents", "Find scoped passages for up to three questions"),
        AIFunctionFactory.Create((string? fileName = null) => new AgentStep("get_document_overview", FileName: fileName),
            "get_document_overview", "Read source summaries")
    ];

    public async Task<IReadOnlyList<AgentStep>> PlanAsync(string query, CancellationToken ct)
    {
        var response = await RequestAsync("agent.planner", new { query }, true, ct);
        if (response is null) return [];
        try
        {
            var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Take(3).ToArray();
            var steps = new List<AgentStep>();
            foreach (var call in calls)
            {
                if (!Tools.Any(tool => tool.Name == call.Name)) continue;
                var args = JsonSerializer.SerializeToElement(call.Arguments ?? new Dictionary<string, object?>(), Json);
                if (args.Deserialize<AgentStep>(Json) is { } step) steps.Add(step with { Tool = call.Name });
            }
            if (calls.Length == 0 && LlmJsonExtractor.TryExtractObject(response.Text) is { } text)
            {
                var plan = JsonSerializer.Deserialize<Plan>(text, Json);
                if (plan?.Steps is { } items) steps.AddRange(items.Take(3));
            }
            return steps.Where(s => s is not null && Tools.Any(tool => tool.Name == s.Tool)
                    && s.Query is not { Length: > 4000 } && s.Queries is not { Length: > 3 }
                    && s.Queries?.Any(q => string.IsNullOrWhiteSpace(q) || q.Length > 4000) != true
                    && s.FileName is not { Length: > 255 } && s.Page is not < 1 && s.Year is not (< 1000 or > 9999)
                    && s.Quarter is not (< 1 or > 4) && s.Category is not { Length: > 128 }
                    && s.Tags is not { Length: > 8 } && s.Tags?.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 128) != true)
                .ToArray();
        }
        catch (JsonException) { return []; }
    }

    public async Task<string?> RewriteAsync(string query, string[] missing, CancellationToken ct)
    {
        var response = await RequestAsync("retrieval.crag_rewrite", new { query, missing }, false, ct);
        if (response is null || LlmJsonExtractor.TryExtractObject(response.Text) is not { } text) return null;
        try
        {
            var rewritten = JsonSerializer.Deserialize<Rewrite>(text, Json)?.Query?.Trim();
            return rewritten is { Length: > 0 and <= 4000 } ? rewritten : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<ChatResponse?> RequestAsync(string task, object input, bool tools, CancellationToken ct)
    {
        if (enabled is not null && !await enabled(ct)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var prompt = await prompts.GetAsync(task, timeout.Token);
            return await client.GetResponseAsync([
                new ChatMessage(ChatRole.System, prompt.Body),
                new ChatMessage(ChatRole.User, JsonSerializer.Serialize(input, Json))
            ], new ChatOptions { Tools = tools ? [.. Tools] : null, MaxOutputTokens = tools ? 500 : 200 }, timeout.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    private sealed record Plan(AgentStep[]? Steps);
    private sealed record Rewrite(string? Query);
}
