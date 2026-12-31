using DocMind.Domain.Models;

namespace DocMind.Application.Services;

internal static class MultiBranchFusion
{
    internal static IReadOnlyList<RetrievalResult> Fuse(
        IReadOnlyList<IReadOnlyList<RetrievalResult>> branches, int topK)
    {
        // Order each branch with direct retrieval hits ahead of passive tree-expanded neighbors so
        // earlier-page neighbor chunks never steal RRF rank or branch-reservation slots from an actual hit.
        var orderedBranches = branches.Select(b => b
            .OrderByDescending(h => h.VectorRanked || h.LexicalRanked || h.RrfScore > 0 || h.RerankScore.HasValue)
            .ThenByDescending(h => h.RerankScore ?? h.RrfScore)
            .ToArray()).ToArray();

        var fused = orderedBranches.SelectMany(b => b.Select((hit, i) => (hit, score: 1d / (61 + i))))
            .GroupBy(t => t.hit.ChunkId).Select(g => g.First().hit with
            {
                RrfScore = g.Sum(x => x.score),
                VectorRanked = g.Any(x => x.hit.VectorRanked),
                LexicalRanked = g.Any(x => x.hit.LexicalRanked),
                VectorScore = g.Max(x => x.hit.VectorScore),
                LexicalScore = g.Max(x => x.hit.LexicalScore),
                RerankScore = g.Max(x => x.hit.RerankScore)
            })
            .OrderByDescending(h => h.RrfScore).ToArray();
        var byChunk = fused.ToDictionary(h => h.ChunkId);

        // Reserve at least 1-2 top hits per sub-query branch so one multi-chunk SKU cannot crowd out another SKU.
        var targetCount = Math.Max(topK, Math.Min(orderedBranches.Length * 2, 15));
        var selected = new List<RetrievalResult>(targetCount);
        var seen = new HashSet<Guid>();
        var reservedPerBranch = orderedBranches.Length <= 3 ? 2 : 1;
        foreach (var branch in orderedBranches)
        {
            var added = 0;
            foreach (var hit in branch)
            {
                if (added >= reservedPerBranch || selected.Count >= targetCount) break;
                if (seen.Add(hit.ChunkId))
                {
                    selected.Add(byChunk[hit.ChunkId]);
                    added++;
                }
            }
        }
        foreach (var hit in ReciprocalRankFusion.DiverseTop(fused, targetCount))
        {
            if (selected.Count >= targetCount) break;
            if (seen.Add(hit.ChunkId))
                selected.Add(hit);
        }
        return selected;
    }

    internal sealed record ExpansionBudget(int RemainingTokens, IReadOnlySet<Guid> SeenChunkIds);

    internal static ExpansionBudget ReserveEvidence(
        IReadOnlyList<RetrievalResult> prior, IReadOnlyList<RetrievalResult> fused, int fullBudget)
    {
        // FullContext disabled still permits ordinary tree expansion. Count previous tools and all
        // reserved branch hits first so a missing row can never displace a direct match.
        var remaining = fullBudget > 0 ? fullBudget : DocumentTreeContext.DefaultTokenBudget;
        var seen = new HashSet<Guid>();
        foreach (var hit in prior.Concat(fused))
        {
            if (seen.Add(hit.ChunkId)) remaining -= EvidenceCost(hit);
        }
        return new(remaining, seen);
    }

    internal static IReadOnlyList<RetrievalResult> MergeRows(
        IReadOnlyList<RetrievalResult> fused, IReadOnlyList<RetrievalResult> anchors,
        IReadOnlyList<RetrievalResult> expanded, ExpansionBudget budget)
    {
        var tables = anchors.ToLookup(h => (h.DocumentId, h.NodeId));
        var selected = fused.ToList();
        var remaining = budget.RemainingTokens;
        var missing = expanded
            .Where(h => tables.Contains((h.DocumentId, h.NodeId)) && !budget.SeenChunkIds.Contains(h.ChunkId))
            .DistinctBy(h => h.ChunkId)
            .OrderBy(h => tables[(h.DocumentId, h.NodeId)].Min(a => Math.Abs(a.ChunkIndex - h.ChunkIndex)));
        foreach (var row in missing)
        {
            var cost = EvidenceCost(row);
            if (cost > remaining) continue;
            selected.Add(row);
            remaining -= cost;
        }

        return selected.GroupBy(h => (h.DocumentId, h.NodeId, Chunk: tables.Contains((h.DocumentId, h.NodeId)) ? null : (Guid?)h.ChunkId))
            .SelectMany(group => group.OrderBy(h => h.ChunkIndex)).ToArray();
    }

    private static int EvidenceCost(RetrievalResult hit)
        => EmbeddingBatchExecutor.EstimateTokens(hit.Content)
            + (hit.ContextExcerpt is { } excerpt ? EmbeddingBatchExecutor.EstimateTokens(excerpt) : 0);
}
