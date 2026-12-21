using DocMind.Domain.Models;

namespace DocMind.Application.Services;

/// <summary>
/// Combines dense vector similarity rankings and sparse full-text rankings
/// using Reciprocal Rank Fusion (RRF): score = sum(1 / (k + rank_i)).
/// </summary>
public static class ReciprocalRankFusion
{
    public const int DefaultK = 60;

    public static IReadOnlyList<RetrievalResult> Fuse(
        IReadOnlyList<RetrievalResult> vectorCandidates,
        IReadOnlyList<RetrievalResult> lexicalCandidates,
        int topK,
        int k = DefaultK)
    {
        var byChunk = new Dictionary<Guid, FusionAccumulator>();

        for (var i = 0; i < vectorCandidates.Count; i++)
        {
            var item = vectorCandidates[i];
            var rank = i + 1;
            byChunk[item.ChunkId] = new FusionAccumulator(
                item,
                VectorScore: item.VectorScore,
                LexicalScore: 0,
                RrfScore: 1.0 / (k + rank));
        }

        for (var i = 0; i < lexicalCandidates.Count; i++)
        {
            var item = lexicalCandidates[i];
            var rank = i + 1;
            var lexicalContribution = 1.0 / (k + rank);

            if (byChunk.TryGetValue(item.ChunkId, out var existing))
            {
                byChunk[item.ChunkId] = existing with
                {
                    LexicalScore = item.LexicalScore,
                    RrfScore = existing.RrfScore + lexicalContribution
                };
            }
            else
            {
                byChunk[item.ChunkId] = new FusionAccumulator(
                    item,
                    VectorScore: 0,
                    LexicalScore: item.LexicalScore,
                    RrfScore: lexicalContribution);
            }
        }

        return byChunk.Values
            .OrderByDescending(x => x.RrfScore)
            .ThenByDescending(x => x.VectorScore)
            .Take(topK)
            .Select(x => x.Item with
            {
                VectorScore = Math.Round(x.VectorScore, 4),
                LexicalScore = Math.Round(x.LexicalScore, 4),
                RrfScore = Math.Round(x.RrfScore, 6)
            })
            .ToList();
    }

    private sealed record FusionAccumulator(
        RetrievalResult Item,
        double VectorScore,
        double LexicalScore,
        double RrfScore);
}
