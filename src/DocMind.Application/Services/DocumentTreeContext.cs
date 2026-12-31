using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public static class DocumentTreeContext
{
    internal const int DefaultTokenBudget = 4096;

    internal static bool IsTableRegion(DocumentSourceMeta? meta)
        => string.Equals(meta?.RegionType, "table", StringComparison.OrdinalIgnoreCase);

    public static bool IsTableNode(DocumentNode node)
        => node.NodeType == DocumentNodeType.Table
            || (node.NodeType == DocumentNodeType.Figure
                && IsTableRegion(DocumentSourceMeta.Deserialize(node.SourceMetaJson)));

    public static bool IsTableHit(RetrievalResult hit)
        => hit.SourceMeta?.Sheet is not null || IsTableRegion(hit.SourceMeta);

    public static bool IsWithin(string path, string ancestor)
        => path == ancestor || path.StartsWith(ancestor + ".", StringComparison.Ordinal);

    public static HashSet<Guid> AncestorIds(IEnumerable<DocumentNode> nodes, IEnumerable<Guid?> changedIds)
    {
        var lookup = nodes.ToDictionary(node => node.Id);
        var affected = new HashSet<Guid>();
        foreach (var changedId in changedIds)
        {
            var current = changedId;
            while (current is Guid id && lookup.TryGetValue(id, out var node) && affected.Add(id))
                current = node.ParentId;
        }
        return affected;
    }

    internal static DocumentNode? ResolveExpansionBranch(Guid? nodeId,
        IReadOnlyDictionary<Guid, DocumentNode> nodes, IReadOnlySet<Guid> tableIds)
    {
        if (nodeId is not Guid id || !nodes.TryGetValue(id, out var node)) return null;
        return tableIds.Contains(id) || node.ParentId is null ? node : nodes.GetValueOrDefault(node.ParentId.Value);
    }

    public static IReadOnlyList<RetrievalResult> Expand(
        IReadOnlyList<RetrievalResult> hits, IReadOnlyList<DocumentNode> nodes,
        IReadOnlyList<RetrievalResult> eligibleNeighbors, int limit, int tokenBudget = DefaultTokenBudget)
    {
        var lookup = nodes.ToDictionary(node => node.Id);
        var tableIds = nodes.Where(IsTableNode).Select(n => n.Id).ToHashSet();
        var seen = hits.Select(h => h.ChunkId).ToHashSet();
        var remaining = tokenBudget - hits.Sum(h => EmbeddingBatchExecutor.EstimateTokens(h.Content));
        var neighbors = eligibleNeighbors.ToLookup(h => (h.DocumentId, h.ChunkIndex));
        var segments = new Dictionary<Guid, List<RetrievalResult>>();
        foreach (var hit in hits.OrderByDescending(h => IsTable(h)))
        {
            if (limit <= 0 || remaining <= 0) break;
            var branch = ResolveExpansionBranch(hit.NodeId, lookup, tableIds);
            if (branch is null) continue;
            var segment = new List<RetrievalResult>();
            segments[hit.ChunkId] = segment;
            foreach (var step in new[] { -1, 1 })
            {
                for (var index = hit.ChunkIndex + step; limit > 0; index += step)
                {
                    var next = neighbors[(hit.DocumentId, index)].FirstOrDefault(h =>
                        h.NodeId is Guid key && lookup.TryGetValue(key, out var candidate)
                        && IsWithin(candidate.Path, branch.Path));
                    if (next is null || seen.Contains(next.ChunkId)) break;
                    var cost = EmbeddingBatchExecutor.EstimateTokens(next.Content);
                    if (cost > remaining) break;
                    segment.Add(next);
                    seen.Add(next.ChunkId);
                    remaining -= cost;
                    limit--;
                }
            }
        }
        // Keep chunks from the same logical node in strict ascending reading order while placing
        // cross-section sibling neighbors after the matched node so sibling context cannot hijack citation [1].
        var selected = hits.SelectMany(h =>
        {
            var expanded = segments.GetValueOrDefault(h.ChunkId) ?? [];
            var sameNode = expanded.Where(x => x.NodeId == h.NodeId).Append(h).OrderBy(x => x.ChunkIndex);
            var siblingNodes = expanded.Where(x => x.NodeId != h.NodeId).OrderBy(x => x.ChunkIndex);
            return sameNode.Concat(siblingNodes);
        });
        return selected.GroupBy(h => (h.DocumentId, Branch: IsTable(h) ? TableId(h) : h.ChunkId))
            .SelectMany(group => group.OrderBy(h => h.ChunkIndex))
            .Select(h => h with { Breadcrumb = BuildBreadcrumb(h.NodeId, lookup) ?? h.Breadcrumb }).ToArray();

        Guid TableId(RetrievalResult hit)
        {
            var node = lookup[hit.NodeId!.Value];
            return node.ParentId is Guid parent && tableIds.Contains(parent)
                ? parent : node.Id;
        }

        bool IsTable(RetrievalResult hit) => hit.NodeId is Guid id && lookup.TryGetValue(id, out var node)
            && (tableIds.Contains(id) || node.ParentId is Guid parent && tableIds.Contains(parent));
    }

    public static string? BuildBreadcrumb(Guid? nodeId, IReadOnlyDictionary<Guid, DocumentNode> lookup)
    {
        if (nodeId is not Guid id || !lookup.TryGetValue(id, out var node)) return null;
        var titles = new Stack<string>();
        for (DocumentNode? ancestor = node; ancestor is not null;
             ancestor = ancestor.ParentId is Guid parent ? lookup.GetValueOrDefault(parent) : null)
        {
            titles.Push(ancestor.Title);
        }
        return DocumentTreeBuilder.Truncate(string.Join(" / ", titles), 512);
    }

    public static RetrievalResult AsEvidence(KnowledgeDocument document, DocumentChunk chunk, double score = 0)
        => new(chunk.Id, chunk.DocumentId, document.FileName, chunk.ChunkIndex, chunk.Content, chunk.SectionTitle,
            chunk.PageNumber, score, 0, score, chunk.IsOcr, chunk.OcrConfidence, chunk.NeedsReview,
            chunk.NodeId, DocumentSourceMeta.Deserialize(chunk.SourceMetaJson));
}
