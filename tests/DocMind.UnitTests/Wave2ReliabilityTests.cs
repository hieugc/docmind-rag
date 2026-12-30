using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class Wave2ReliabilityTests
{
    [Fact]
    public void StreamingCitationFilter_FiltersInvalidIndicesInsideCommaSeparatedBrackets()
    {
        var filter = new StreamingCitationFilter(maxCitationIndex: 3);
        var output = filter.Process("Confirmed by [1, 99] and [0, 2, 50] and [99, 100].") + filter.Flush();

        Assert.Equal("Confirmed by [1] and [2] and .", output);
    }

    [Fact]
    public void DocumentTreeContext_Expand_PreservesAscendingChunkOrderForNonTableNodes()
    {
        var docId = Guid.NewGuid();
        var sectionId = Guid.NewGuid();
        var leafId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var notebookId = Guid.NewGuid();
        var nodes = new[]
        {
            new DocumentNode
            {
                Id = sectionId, TenantId = tenantId, NotebookId = notebookId, DocumentId = docId,
                ParentId = null, Path = "1", NodeType = DocumentNodeType.Section, Title = "Policy", Depth = 1, OrderIndex = 0
            },
            new DocumentNode
            {
                Id = leafId, TenantId = tenantId, NotebookId = notebookId, DocumentId = docId,
                ParentId = sectionId, Path = "1.1", NodeType = DocumentNodeType.Paragraph, Title = "Clause", Depth = 2, OrderIndex = 1
            }
        };
        var c4 = new RetrievalResult(Guid.NewGuid(), docId, "doc.pdf", 4, "Chunk 4 text", "Policy", 1, 0.5, 0.5, 0.5, NodeId: leafId);
        var c5 = new RetrievalResult(Guid.NewGuid(), docId, "doc.pdf", 5, "Chunk 5 hit", "Policy", 1, 0.9, 0.9, 0.9, NodeId: leafId);
        var c6 = new RetrievalResult(Guid.NewGuid(), docId, "doc.pdf", 6, "Chunk 6 text", "Policy", 1, 0.4, 0.4, 0.4, NodeId: leafId);

        var expanded = DocumentTreeContext.Expand([c5], nodes, [c4, c5, c6], limit: 2);

        Assert.Equal([4, 5, 6], expanded.Select(x => x.ChunkIndex).ToArray());
    }

    [Fact]
    public void DocumentTreeContext_Expand_KeepsMatchedSectionAheadOfEarlierSiblingSection()
    {
        var docId = Guid.NewGuid();
        var sec1 = Guid.NewGuid();
        var sec2 = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var notebookId = Guid.NewGuid();
        var nodes = new[]
        {
            new DocumentNode
            {
                Id = docId, TenantId = tenantId, NotebookId = notebookId, DocumentId = docId,
                ParentId = null, Path = "doc", NodeType = DocumentNodeType.Document, Title = "hiring.md", Depth = 0, OrderIndex = 0
            },
            new DocumentNode
            {
                Id = sec1, TenantId = tenantId, NotebookId = notebookId, DocumentId = docId,
                ParentId = docId, Path = "doc.s1", NodeType = DocumentNodeType.Section, Title = "Interview", Depth = 1, OrderIndex = 1
            },
            new DocumentNode
            {
                Id = sec2, TenantId = tenantId, NotebookId = notebookId, DocumentId = docId,
                ParentId = docId, Path = "doc.s2", NodeType = DocumentNodeType.Section, Title = "Offers", Depth = 1, OrderIndex = 2
            }
        };
        var interview = new RetrievalResult(Guid.NewGuid(), docId, "hiring.md", 0, "Interview", "Interview", 1, 0, 0, 0, NodeId: sec1);
        var offers = new RetrievalResult(Guid.NewGuid(), docId, "hiring.md", 1, "Offers", "Offers", 1, 0.9, 0.9, 0.9, NodeId: sec2);

        var expanded = DocumentTreeContext.Expand([offers], nodes, [interview], limit: 2);

        Assert.Equal([offers.ChunkId, interview.ChunkId], expanded.Select(x => x.ChunkId).ToArray());
    }
}
