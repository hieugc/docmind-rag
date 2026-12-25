using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public static class DocumentTreeContext
{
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

    public static IReadOnlyList<RetrievalResult> Expand(
        IReadOnlyList<RetrievalResult> hits, IReadOnlyList<DocumentNode> nodes,
        IReadOnlyList<RetrievalResult> eligibleNeighbors, int limit)
    {
        var lookup = nodes.ToDictionary(node => node.Id);
        var expanded = new List<RetrievalResult>(hits.Count + limit);
        var seen = hits.Select(hit => hit.ChunkId).ToHashSet();
        var remaining = limit;
        var budget = 2400;
        foreach (var hit in hits)
        {
            if (hit.NodeId is not Guid id || !lookup.TryGetValue(id, out var node))
            {
                expanded.Add(hit);
                continue;
            }

            var breadcrumb = BuildBreadcrumb(id, lookup);
            expanded.Add(hit with { Breadcrumb = breadcrumb });

            if (remaining == 0 || budget == 0 || node.ParentId is not Guid parentId
                || !lookup.TryGetValue(parentId, out var parentNode))
            {
                continue;
            }

            var neighbor = eligibleNeighbors.Where(candidate => candidate.NodeId is Guid candidateId
                    && lookup.TryGetValue(candidateId, out var candidateNode)
                    && IsWithin(candidateNode.Path, parentNode.Path) && !seen.Contains(candidate.ChunkId))
                .OrderBy(candidate => Math.Abs(candidate.ChunkIndex - hit.ChunkIndex))
                .FirstOrDefault();
            if (neighbor is null) continue;
            var content = DocumentTreeBuilder.Truncate(neighbor.Content, Math.Min(budget, 600));
            expanded.Add(neighbor with { Content = content });
            seen.Add(neighbor.ChunkId);
            remaining--;
            budget -= content.Length;
        }
        return expanded;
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
