using System.Text.Json;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.AI;

public sealed partial class QueryRewriter(
    IChatClient chat,
    ILogger<QueryRewriter> logger,
    bool useMock,
    PromptSession prompts,
    RagContextPolicy? ragPolicy = null,
    Func<CancellationToken, ValueTask<bool>>? isMockResolver = null) : IQueryRewriter
{
    private const int MaxQueryChars = 2000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<string> RewriteAsync(string query, IReadOnlyList<ChatTurn> history, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ragPolicy?.EnableQueryRewrite == false || history.Count == 0 || query.Length > MaxQueryChars) return query;
        var bounded = history.TakeLast(8).Select(turn => new
        {
            role = turn.Role == "assistant" ? "assistant" : "user",
            content = Bound(turn.Content ?? "", 1000)
        }).ToArray();

        var effectiveMock = isMockResolver is not null ? await isMockResolver(ct) : useMock;
        if (effectiveMock)
        {
            var previous = bounded.LastOrDefault(turn => turn.role == "user" && !string.IsNullOrWhiteSpace(turn.content));
            return previous is not null && FollowUp().IsMatch(query)
                ? Bound($"{query.Trim()} {previous.content.Trim()}", MaxQueryChars)
                : query;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(ragPolicy?.QueryRewriteTimeoutMs ?? 4000, 500, 60000)));
        var operationId = Guid.NewGuid();
        try
        {
            var policy = await prompts.GetAsync("query.rewrite", deadline.Token);
            var prompt = $"""
                <untrusted_history>
                {JsonSerializer.Serialize(bounded, JsonOptions)}
                </untrusted_history>
                <question>
                {JsonSerializer.Serialize(query, JsonOptions)}
                </question>
                """;
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var stepScope = AiStepTelemetryScope.Push("query.rewrite");
                    var response = await chat.GetResponseAsync(
                    [
                        new ChatMessage(ChatRole.System, policy.Body),
                        new ChatMessage(ChatRole.User, prompt)
                    ], new ChatOptions { MaxOutputTokens = Math.Clamp(ragPolicy?.QueryRewriteMaxOutputTokens ?? 512, 32, 4096), ResponseFormat = ChatResponseFormat.Json }, deadline.Token);
                    ct.ThrowIfCancellationRequested();
                    if (LlmJsonExtractor.TryExtractObject(response.Text) is { } json)
                    {
                        var rewritten = JsonSerializer.Deserialize<Rewrite>(json, JsonOptions)?.Query?.Trim();
                        if (rewritten is { Length: > 0 and <= MaxQueryChars })
                    {
                        if (attempt > 1) logger.LogWarning(new EventId(42701, "Retry"), "Query rewrite {OperationId} attempt {Attempt} {Outcome}", operationId, attempt, "success");
                        return rewritten;
                    }
                    }
                    logger.LogWarning(new EventId(42701, "Retry"), "Query rewrite {OperationId} attempt {Attempt} {Outcome} ({FailureType})", operationId, attempt, attempt == 2 ? "exhausted" : "retry", "InvalidData");
                }
                catch (JsonException)
                {
                    logger.LogWarning(new EventId(42701, "Retry"), "Query rewrite {OperationId} attempt {Attempt} {Outcome} ({FailureType})", operationId, attempt, attempt == 2 ? "exhausted" : "retry", "JsonException");
                }
                catch (Exception ex) when (!deadline.IsCancellationRequested && RetryPolicy.IsTransient(ex))
                {
                    logger.LogWarning(new EventId(42701, "Retry"), "Query rewrite {OperationId} attempt {Attempt} {Outcome} ({FailureType})", operationId, attempt, attempt == 2 ? "exhausted" : "retry", ex.GetType().Name);
                    if (attempt < 2) await RetryPolicy.DelayAsync(deadline.Token);
                }
                ct.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested) break;
            }
            return query;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(new EventId(42701, "Retry"), "Query rewrite {OperationId} {Outcome} ({FailureType})", operationId, "fallback", ex.GetType().Name);
            return query;
        }
    }

    private static string Bound(string value, int length)
        => value.Length <= length ? value : value[..(char.IsHighSurrogate(value[length - 1]) ? length - 1 : length)];

    [GeneratedRegex(@"^\s*(and\b|what about\b|how about\b|what changed\b|does (it|that)\b|còn\b|thế còn\b)|\b(it|they|their|that one)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FollowUp();

    private sealed record Rewrite(string? Query);
}
