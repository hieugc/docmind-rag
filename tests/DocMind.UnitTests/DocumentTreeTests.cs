using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class DocumentTreeTests
{
    [Fact]
    public void TreePathsAreStableAndSiblingScopesRequireWholePathLabels()
    {
        var document = new KnowledgeDocument { FileName = "guide.md", ContentType = "text/markdown", ContentHash = "fixture" };
        var parent = new DocumentBranch("part-1", DocumentNodeType.Chapter, "Chapter 1");
        var child = new DocumentBranch("section", DocumentNodeType.Section, "Introduction");
        var sibling = new DocumentBranch("part-10", DocumentNodeType.Chapter, "Chapter 10");
        var segment = new ParsedSegment("Intro", null, "Introduction", TreePath: [parent, child]);
        var tree = new DocumentTreeBuilder(document);
        var childId = tree.Add(segment, 0);
        var neighbor = tree.Add(new ParsedSegment("Neighbor", null, "Chapter 10", TreePath: [sibling]), 1);
        var nodes = tree.Build().ToDictionary(node => node.Id);

        Assert.Equal(childId, new DocumentTreeBuilder(document).Add(segment, 0));
        Assert.True(DocumentTreeContext.IsWithin(nodes[childId].Path, nodes[nodes[childId].ParentId!.Value].Path));
        Assert.False(DocumentTreeContext.IsWithin(nodes[childId].Path, nodes[neighbor].Path));
        Assert.False(DocumentTreeContext.IsWithin("doc.part_10.item_1", "doc.part_1"));
        Assert.Equal(new HashSet<Guid> { childId, nodes[childId].ParentId!.Value, document.Id },
            DocumentTreeContext.AncestorIds(nodes.Values, [childId]));
    }

    [Fact]
    public void ExpansionUsesOnlyScopedEvidenceWithinTheParentSubtree()
    {
        var doc = new KnowledgeDocument { FileName = "handbook.pdf", ContentType = "application/pdf", ContentHash = "fixture" };
        var source = new DocumentSourceMeta(Page: 2, FigureIndex: 1);
        var builder = new DocumentTreeBuilder(doc);
        var figure = builder.Add(new ParsedSegment("Diagram evidence", 2, "Figure", SourceMeta: source), 0);
        var sibling = builder.Add(new ParsedSegment("Page prose", 2, "Page 2"), 1);
        var otherPage = builder.Add(new ParsedSegment("Unrelated page", 10, "Page 10"), 2);
        RetrievalResult Hit(Guid node, string text, int order) =>
            new(Guid.NewGuid(), doc.Id, doc.FileName, order, text, null, 2, 0, 0, 0, NodeId: node);
        var first = Hit(figure, "Diagram evidence", 0);
        var allowed = Hit(sibling, "Page prose", 1);
        var forbidden = Hit(otherPage, "Unrelated page", 2);

        var expanded = DocumentTreeContext.Expand([first], builder.Build(), [allowed, forbidden], 3);
        Assert.Equal(new[] { first.ChunkId, allowed.ChunkId }, expanded.Select(hit => hit.ChunkId));
        Assert.Contains("Page 2 / Figure", expanded[0].Breadcrumb);
        Assert.Single(DocumentTreeContext.Expand([first], builder.Build(), [forbidden], 3));
    }
}
