using System.Security.Cryptography;
using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public sealed class DocumentTreeBuilder(KnowledgeDocument document)
{
    private readonly Dictionary<(Guid Parent, string Key), DocumentNode> _branches = new();
    private DocumentNode _root = CreateRoot(document);

    public static DocumentNode CreateRoot(KnowledgeDocument document) => new()
    {
        Id = document.Id,
        DocumentId = document.Id,
        TenantId = document.TenantId,
        NotebookId = document.NotebookId,
        Path = $"doc_{document.Id:N}",
        NodeType = DocumentNodeType.Document,
        Title = TextNormalizer.StripNul(document.FileName),
        Depth = 0,
        OrderIndex = 0
    };

    public IReadOnlyList<DocumentNode> Build() => [_root, .. _branches.Values.OrderBy(node => node.OrderIndex)];

    public Guid Add(ParsedSegment segment, int index)
    {
        var path = segment.TreePath ?? InferBranches(segment, index);
        var segmentPage = segment.PageNumber ?? segment.SourceMeta?.Page;
        _root = WithUpdatedPageRange(_root, segmentPage);
        var node = _root;
        foreach (var branch in path)
        {
            var key = (node.Id, branch.Key);
            if (!_branches.TryGetValue(key, out var child))
            {
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{node.Id:N}:{branch.Key}"));
                var id = new Guid(hash.AsSpan(0, 16));
                child = new DocumentNode
                {
                    Id = id,
                    TenantId = document.TenantId,
                    NotebookId = document.NotebookId,
                    DocumentId = document.Id,
                    ParentId = node.Id,
                    Path = $"{node.Path}.n_{id:N}",
                    NodeType = branch.Type,
                    Title = Truncate(TextNormalizer.StripNul(branch.Title), 512),
                    Depth = node.Depth + 1,
                    OrderIndex = _branches.Count + 1,
                    SourceMetaJson = DocumentSourceMeta.Serialize(SpreadsheetProfiles.CleanSheetMetadata(branch.SourceMeta))
                };
                _branches.Add(key, child);
            }
            child = WithUpdatedPageRange(child, segmentPage);
            _branches[key] = child;
            node = child;
        }
        return node.Id;
    }

    private static DocumentNode WithUpdatedPageRange(DocumentNode node, int? page)
    {
        if (page is not int p || p <= 0) return node;
        var meta = DocumentSourceMeta.Deserialize(node.SourceMetaJson) ?? new DocumentSourceMeta();
        var start = meta.Page is int curStart ? Math.Min(curStart, p) : p;
        var end = meta.EndPage is int curEnd ? Math.Max(curEnd, p) : Math.Max(start, p);
        if (meta.Page == start && meta.EndPage == end) return node;
        return node with { SourceMetaJson = DocumentSourceMeta.Serialize(meta with { Page = start, EndPage = end }) };
    }

    private static IReadOnlyList<DocumentBranch> InferBranches(ParsedSegment segment, int index)
    {
        var meta = SpreadsheetProfiles.CleanSheetMetadata(segment.SourceMeta);
        var title = segment.SectionTitle ?? $"Paragraph {index + 1}";
        if (segment.PageNumber is int page)
        {
            var pageBranch = new DocumentBranch($"page-{page}", DocumentNodeType.Page, $"Page {page}",
                new DocumentSourceMeta(Page: page));
            if (meta?.Sheet is { } pageSheet)
                return [pageBranch, new DocumentBranch($"table-sheet-{pageSheet}", DocumentNodeType.Table, title, meta)];
            if (DocumentTreeContext.IsTableRegion(meta))
            {
                var key = meta?.FigureIndex is int tableFigure ? $"table-fig-{tableFigure}" : $"table-{index}";
                return [pageBranch, new DocumentBranch(key, DocumentNodeType.Table, title, meta)];
            }
            if (meta?.FigureIndex is int figure)
                return [pageBranch, new DocumentBranch($"figure-{figure}", DocumentNodeType.Figure, title, meta)];
            return [pageBranch, new DocumentBranch(segment.IsOcr ? "ocr" : $"section-{index}", DocumentNodeType.Section, title, meta)];
        }
        if (meta?.Sheet is { } sheet)
        {
            return
            [
                new DocumentBranch($"sheet-{sheet}", DocumentNodeType.Sheet, sheet, new DocumentSourceMeta(Sheet: sheet)),
                new DocumentBranch($"rows-{meta.RowStart}-{meta.RowEnd}", DocumentNodeType.Table, title, meta)
            ];
        }
        return [new DocumentBranch($"section-{index}", DocumentNodeType.Section, title, meta)];
    }

    internal static string Truncate(string value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || maxChars <= 0) return string.Empty;
        if (value.Length <= maxChars) return value;
        return value[..(char.IsHighSurrogate(value[maxChars - 1]) ? maxChars - 1 : maxChars)];
    }
}
