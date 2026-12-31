using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class PageIndexAndEntityExtractorTests
{
    [Fact]
    public void DocumentTreeBuilder_TracksStartAndEndPageRangesAcrossDocumentAndSharedBranches()
    {
        var doc = new KnowledgeDocument
        {
            FileName = "multi_page_contract.pdf",
            ContentType = "application/pdf",
            ContentHash = "hash-1"
        };
        var builder = new DocumentTreeBuilder(doc);
        var chapter = new DocumentBranch("chapter-2", DocumentNodeType.Section, "Chuong II");

        builder.Add(new ParsedSegment("Dieu 5 page 2", PageNumber: 2, SectionTitle: "Chuong II > Dieu 5", TreePath: [chapter]), 0);
        builder.Add(new ParsedSegment("Dieu 6 page 4", PageNumber: 4, SectionTitle: "Chuong II > Dieu 6", TreePath: [chapter]), 1);

        var nodes = builder.Build();
        var rootMeta = DocumentSourceMeta.Deserialize(nodes[0].SourceMetaJson);
        Assert.Equal(2, rootMeta?.Page);
        Assert.Equal(4, rootMeta?.EndPage);

        var chapterNode = Assert.Single(nodes, n => n.Title == "Chuong II");
        var chapterMeta = DocumentSourceMeta.Deserialize(chapterNode.SourceMetaJson);
        Assert.Equal(2, chapterMeta?.Page);
        Assert.Equal(4, chapterMeta?.EndPage);
    }

    [Fact]
    public void DocumentEntityExtractor_KeepsDistinctVendorsAndContractsPerSourceWithoutMergingAliases()
    {
        var docA = new KnowledgeDocument
        {
            FileName = "alpha.md",
            ContentType = "text/markdown",
            ContentHash = "a",
            Version = 1,
            Chunks =
            [
                new DocumentChunk
                {
                    Content = "Vendor: Alpha Marine\nContract: HD-2027-01\nSKU: TURB-900X",
                    PageNumber = 1,
                    SectionTitle = "Quote A"
                }
            ]
        };
        var docB = new KnowledgeDocument
        {
            FileName = "alpha_trading.md",
            ContentType = "text/markdown",
            ContentHash = "b",
            Version = 1,
            Chunks =
            [
                new DocumentChunk
                {
                    Content = "Vendor: Alpha Trading Co\nContract: HD-2027-09\nSKU: TURB-900X",
                    PageNumber = 2,
                    SectionTitle = "Quote B"
                }
            ]
        };

        var linksA = DocumentEntityExtractor.Extract(docA);
        var linksB = DocumentEntityExtractor.Extract(docB);

        var skuA = Assert.Single(linksA, l => l.EntityType == DocumentEntityType.Sku && l.NormalizedKey == "TURB-900X");
        var skuB = Assert.Single(linksB, l => l.EntityType == DocumentEntityType.Sku && l.NormalizedKey == "TURB-900X");
        Assert.Equal("Alpha Marine", skuA.VendorHint);
        Assert.Equal("Alpha Trading Co", skuB.VendorHint);
        Assert.NotEqual(skuA.DocumentId, skuB.DocumentId);

        Assert.Contains(linksA, l => l.EntityType == DocumentEntityType.Contract && l.NormalizedKey == "HD-2027-01");
        Assert.Contains(linksB, l => l.EntityType == DocumentEntityType.Contract && l.NormalizedKey == "HD-2027-09");
    }
}
