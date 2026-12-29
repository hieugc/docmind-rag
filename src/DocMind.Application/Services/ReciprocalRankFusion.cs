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
        int k = DefaultK,
        double vectorWeight = 1.0,
        double lexicalWeight = 1.0,
        IReadOnlyDictionary<Guid, double>? documentBoosts = null)
    {
        var byChunk = new Dictionary<Guid, FusionAccumulator>();

        for (var i = 0; i < vectorCandidates.Count; i++)
        {
            var item = vectorCandidates[i];
            var rank = i + 1;
            byChunk[item.ChunkId] = new FusionAccumulator(
                item with { VectorRanked = true },
                VectorScore: item.VectorScore,
                LexicalScore: 0,
                RrfScore: vectorWeight / (k + rank));
        }

        for (var i = 0; i < lexicalCandidates.Count; i++)
        {
            var item = lexicalCandidates[i];
            var rank = i + 1;
            var lexicalContribution = lexicalWeight / (k + rank);

            if (byChunk.TryGetValue(item.ChunkId, out var existing))
            {
                byChunk[item.ChunkId] = existing with
                {
                    Item = existing.Item with { LexicalRanked = true },
                    LexicalScore = item.LexicalScore,
                    RrfScore = existing.RrfScore + lexicalContribution
                };
            }
            else
            {
                byChunk[item.ChunkId] = new FusionAccumulator(
                    item with { LexicalRanked = true },
                    VectorScore: 0,
                    LexicalScore: item.LexicalScore,
                    RrfScore: lexicalContribution);
            }
        }

        var ranked = byChunk.Values
            .Select(x =>
            {
                if (documentBoosts is null || !documentBoosts.TryGetValue(x.Item.DocumentId, out var boost) || boost <= 0)
                    return x;
                var boosted = x.RrfScore * (1.0 + 0.85 * Math.Clamp(boost, 0.0, 1.0));
                return x with { RrfScore = boosted };
            })
            .OrderByDescending(x => x.RrfScore)
            .ThenByDescending(x => x.VectorScore)
            .Select(x => x.Item with
            {
                VectorScore = Math.Round(x.VectorScore, 4),
                LexicalScore = Math.Round(x.LexicalScore, 4),
                RrfScore = Math.Round(x.RrfScore, 6)
            })
            .ToList();
        return DiverseTop(ranked, topK);
    }

    public static IReadOnlyList<RetrievalResult> DiverseTop(IReadOnlyList<RetrievalResult> ranked, int topK)
        => DiverseTop(ranked, topK, hit => hit.RrfScore, 0.5);

    internal static IReadOnlyList<RetrievalResult> DiverseTop(IReadOnlyList<RetrievalResult> ranked, int topK,
        Func<RetrievalResult, double?> score, double minimumRatio)
    {
        if (topK <= 0) return [];
        if (ranked.Count <= topK) return ranked;
        // Rank-only rerankers and non-positive scores have no meaningful relative cutoff.
        if (score(ranked[0]) is not double best || !double.IsFinite(best) || best <= 0)
            return ranked.Take(topK).ToArray();
        var threshold = best * minimumRatio;
        var selected = ranked.Where(hit => score(hit) >= threshold)
            .DistinctBy(hit => hit.DocumentId).Take(topK).Select(hit => hit.ChunkId).ToHashSet();
        foreach (var hit in ranked)
        {
            if (selected.Count >= topK) break;
            selected.Add(hit.ChunkId);
        }
        return ranked.Where(hit => selected.Contains(hit.ChunkId)).ToArray();
    }

    private sealed record FusionAccumulator(
        RetrievalResult Item,
        double VectorScore,
        double LexicalScore,
        double RrfScore);
}
