using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Abstractions;

public interface IOcrEscalationResolver
{
    ValueTask<(IChatClient Client, string Provider, string Model)?> TryResolveAsync(
        string primaryProvider, string primaryModel, CancellationToken ct = default);
}

public interface IQueryRewriter
{
    Task<string> RewriteAsync(string query, IReadOnlyList<ChatTurn> history, CancellationToken ct = default);
}

public sealed record GroundingScores(double FaithfulnessScore, double CitationAccuracy);

public sealed record GroundingEvaluation(
    GroundingScores? Scores,
    string Status,
    int ClaimCount = 0,
    int CitationCount = 0,
    double? CitationRecall = null,
    int OutOfRangeCitationsCount = 0,
    double? AnswerRelevancy = null);

public interface IGroundingJudge
{
    Task<GroundingScores?> JudgeAsync(
        string query, string answer, IReadOnlyList<RetrievalResult> evidence, CancellationToken ct = default);

    async Task<GroundingEvaluation> JudgeDetailedAsync(
        string query, string answer, IReadOnlyList<RetrievalResult> evidence, CancellationToken ct = default)
    {
        var scores = await JudgeAsync(query, answer, evidence, ct);
        return new GroundingEvaluation(
            scores,
            scores is null ? GroundingStatuses.Unavailable : GroundingStatuses.Scored);
    }

    Task<double?> JudgeAnswerRelevancyAsync(
        string query, string answer, bool expectRefusal = false, CancellationToken ct = default)
        => Task.FromResult<double?>(null);
}
