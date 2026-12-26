using System.Text.Json;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.AI;

public sealed partial class GroundingJudge(
    IChatClient chat,
    ILogger<GroundingJudge> logger,
    bool useMock,
    PromptSession prompts,
    RagContextPolicy? ragPolicy = null,
    Func<CancellationToken, ValueTask<bool>>? isMockResolver = null,
    TimeProvider? timeProvider = null) : IGroundingJudge
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<GroundingScores?> JudgeAsync(
        string query, string answer, IReadOnlyList<RetrievalResult> evidence, CancellationToken ct = default)
        => (await JudgeDetailedAsync(query, answer, evidence, ct)).Scores;

    public async Task<GroundingEvaluation> JudgeDetailedAsync(
        string query, string answer, IReadOnlyList<RetrievalResult> evidence, CancellationToken ct = default)
    {
        if (answer.Length is 0 or > 12_000 || IsRefusal(answer))
            return new GroundingEvaluation(null, GroundingStatuses.Refusal);
        const string lead = "Based on the retrieved documentation, ";
        if (answer.StartsWith(lead, StringComparison.Ordinal)) answer = answer[lead.Length..];

        var claims = ExtractClaims(answer);
        var citationCount = claims.Sum(c => c.Citations.Length);
        var outOfRange = claims.SelectMany(c => c.Citations).Count(id => id < 1 || id > evidence.Count);
        if (claims.Length is 0 or > 100)
            return new GroundingEvaluation(null, GroundingStatuses.NoClaims, claims.Length, citationCount, null, outOfRange);

        var references = evidence.Select(hit => hit.Content).ToArray();
        int[][]? support;
        var failureStatus = GroundingStatuses.Scored;
        var effectiveMock = isMockResolver is not null ? await isMockResolver(ct) : useMock;
        if (effectiveMock)
        {
            var normalizedReferences = references.Select(Normalize).ToArray();
            support = claims.Select(claim =>
            {
                var text = Normalize(claim.Text);
                return normalizedReferences.Select((passage, index) => new { passage, index })
                    .Where(item => text.Length > 0 && item.passage.Contains(text, StringComparison.Ordinal))
                    .Select(item => item.index + 1).ToArray();
            }).ToArray();
        }
        else
        {
            (support, failureStatus) = await JudgeWithModelAsync(query, claims, references, ct);
        }

        if (support is null)
            return new GroundingEvaluation(null, failureStatus, claims.Length, citationCount, null, outOfRange);

        var citations = claims.SelectMany((claim, index) => claim.Citations.Select(reference => support[index].Contains(reference)))
            .ToArray();
        var supportedIndices = Enumerable.Range(0, claims.Length).Where(index => support[index].Length > 0).ToArray();
        var citationRecall = supportedIndices.Length == 0
            ? 0.0
            : supportedIndices.Count(index => claims[index].Citations.Any(reference => support[index].Contains(reference)))
                / (double)supportedIndices.Length;
        var scores = new GroundingScores(
            supportedIndices.Length / (double)claims.Length,
            citations.Length == 0 ? 0 : citations.Count(correct => correct) / (double)citations.Length);
        return new GroundingEvaluation(scores, GroundingStatuses.Scored, claims.Length, citationCount, citationRecall, outOfRange);
    }

    private static bool IsRefusal(string answer)
        => answer.StartsWith("I could not find relevant information", StringComparison.Ordinal)
            || answer.StartsWith("Không tìm thấy bằng chứng đủ liên quan", StringComparison.Ordinal);

    internal static Claim[] ExtractClaims(string answer)
    {
        var claims = new List<Claim>();
        foreach (var rawLine in answer.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = LeadingListOrHeading().Replace(rawLine, "").Trim();
            if (line.Length == 0) continue;

            foreach (var rawSegment in ClaimBoundaries().Split(line))
            {
                var cleanedPrefix = LeadingOrdinal().Replace(rawSegment, "");
                var citations = CitationPattern().Matches(cleanedPrefix)
                    .Select(match => int.TryParse(match.Groups[1].Value, out var index) ? index : 0)
                    .ToArray();
                var text = TrailingPunctuationSpace().Replace(CitationPattern().Replace(cleanedPrefix, ""), "$1").Trim();
                if (text.Length > 0 && text.Any(char.IsLetterOrDigit))
                    claims.Add(new Claim(text, citations));
            }
        }
        return claims.ToArray();
    }

    private async Task<(int[][]? Support, string FailureStatus)> JudgeWithModelAsync(
        string query, Claim[] claims, string[] passages, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeoutMs = Math.Clamp(ragPolicy?.GroundingJudgeTimeoutMs ?? 45_000, 1_000, 300_000);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        var operationId = Guid.NewGuid();
        try
        {
            var input = JsonSerializer.Serialize(new
            {
                query,
                claims = claims.Select((c, i) => new { id = i + 1, text = c.Text }),
                passages = passages.Select((content, i) => new { id = i + 1, content })
            });
            var policy = await prompts.GetAsync("eval.grounding", deadline.Token);
            var previousInvalid = false;
            var schemaAttempt = 0;
            var rateLimitAttempts = 0;
            var totalAttempts = 0;
            while (schemaAttempt < 2)
            {
                deadline.Token.ThrowIfCancellationRequested();
                totalAttempts++;
                var instructions = previousInvalid ? policy.Correct(claims.Length, passages.Length) : policy.Body;
                try
                {
                    var reply = await chat.GetResponseAsync(
                    [
                        new ChatMessage(ChatRole.System, instructions),
                        new ChatMessage(ChatRole.User, $"<untrusted_evaluation_data>\n{input}\n</untrusted_evaluation_data>")
                    ], new ChatOptions { MaxOutputTokens = Math.Clamp(ragPolicy?.GroundingJudgeMaxOutputTokens ?? 1400, 128, 8192), ResponseFormat = ChatResponseFormat.Json }, deadline.Token);
                    ct.ThrowIfCancellationRequested();
                    var support = ParseSupport(reply.Text, claims.Length, passages.Length);
                    if (support is not null)
                    {
                        if (totalAttempts > 1) logger.LogWarning(new EventId(42701, "Retry"), "Grounding {OperationId} attempt {Attempt} {Outcome}", operationId, totalAttempts, "success");
                        return (support, GroundingStatuses.Scored);
                    }
                    schemaAttempt++;
                    logger.LogWarning(new EventId(42701, "Retry"), "Grounding {OperationId} attempt {Attempt} {Outcome} ({FailureType})", operationId, totalAttempts, schemaAttempt >= 2 ? "exhausted" : "retry", "InvalidData");
                    previousInvalid = true;
                    if (schemaAttempt < 2) await RetryPolicy.DelayAsync(deadline.Token);
                }
                catch (Exception ex) when (!deadline.IsCancellationRequested && RetryPolicy.IsRateLimitedOrOverloaded(ex))
                {
                    rateLimitAttempts++;
                    var exhausted = rateLimitAttempts > 4;
                    logger.LogWarning(new EventId(42701, "Retry"), "Grounding {OperationId} attempt {Attempt} {Outcome} {FailureType}", operationId, totalAttempts, exhausted ? "exhausted" : "retry", ex.GetType().Name);
                    if (exhausted) return (null, GroundingStatuses.Unavailable);
                    await RetryPolicy.DelayRateLimitAsync(ex, rateLimitAttempts, timeProvider, deadline.Token);
                }
                catch (Exception ex) when (!deadline.IsCancellationRequested && RetryPolicy.IsTransient(ex))
                {
                    schemaAttempt++;
                    logger.LogWarning(new EventId(42701, "Retry"), "Grounding {OperationId} attempt {Attempt} {Outcome} {FailureType}", operationId, totalAttempts, schemaAttempt >= 2 ? "exhausted" : "retry", ex.GetType().Name);
                    if (schemaAttempt < 2) await RetryPolicy.DelayAsync(deadline.Token);
                }
            }

            return (null, GroundingStatuses.JudgeInvalidOutput);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(new EventId(42701, "Retry"), "Grounding {OperationId} {Outcome} ({FailureType})", operationId, "fallback", "Timeout");
            return (null, GroundingStatuses.JudgeTimeout);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(new EventId(42701, "Retry"), "Grounding {OperationId} {Outcome} ({FailureType})", operationId, "fallback", ex.GetType().Name);
            return (null, GroundingStatuses.Unavailable);
        }
    }

    private static int[][]? ParseSupport(string? response, int claimCount, int passageCount)
    {
        if (LlmJsonExtractor.TryExtractObject(response) is not { } json) return null;

        try
        {
            var support = JsonSerializer.Deserialize<Judgment>(json, JsonOptions)?.Support;
            return support is not null && support.Length == claimCount
                && support.All(ids => ids is not null && ids.All(id => id >= 1 && id <= passageCount))
                ? support
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Normalize(string text) => string.Join(' ', AccentInsensitiveText.Terms(text));

    [GeneratedRegex(@"\[(\d+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationPattern();

    [GeneratedRegex(@"^\s*(?:#{1,6}\s+|[-*+•]\s+|\d{1,3}[.)]\s+)", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingListOrHeading();

    [GeneratedRegex(@"^\s*\d{1,3}[.)]\s+", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingOrdinal();

    [GeneratedRegex(@"\s+([.!?])$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingPunctuationSpace();

    [GeneratedRegex(@"(?<!(?:^|\s)\d{1,3}\.)(?<=[.!?])\s+(?!\[\d+\])|(?<=\])\s+(?=\p{Lu})", RegexOptions.CultureInvariant)]
    private static partial Regex ClaimBoundaries();

    internal sealed record Claim(string Text, int[] Citations);
    private sealed record Judgment(int[][]? Support);
}
