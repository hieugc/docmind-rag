using DocMind.Domain.Models;

namespace DocMind.Application.Abstractions;

public interface IQueryRewriter
{
    Task<string> RewriteAsync(string query, IReadOnlyList<ChatTurn> history, CancellationToken ct = default);
}

public sealed record GroundingScores(double FaithfulnessScore, double CitationAccuracy);

public interface IGroundingJudge
{
    Task<GroundingScores?> JudgeAsync(
        string query, string answer, IReadOnlyList<RetrievalResult> evidence, CancellationToken ct = default);
}
