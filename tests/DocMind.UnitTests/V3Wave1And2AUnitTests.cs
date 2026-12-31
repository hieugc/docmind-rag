using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class V3Wave1And2AUnitTests
{
    private static KnowledgeDocument Document(string name = "form.pdf")
        => new() { FileName = name, ContentType = "application/pdf", ContentHash = "fixture" };

    [Fact]
    public void NormalizeRemovesNulBeforeComposingUnicodeAndKeepsLiteralEscapeText()
    {
        Assert.Equal("á\nB\\0", TextNormalizer.Normalize(" a\0\u0301 \r\nB\\0\0 "));
        Assert.Equal("", TextNormalizer.Normalize("\0 \0"));
        Assert.Equal("", TextNormalizer.Normalize(null));
    }

    [Fact]
    public void TitlesAndSheetMetadataAreCleanBeforeTruncationAndSerialization()
    {
        var doc = Document("data\0.xlsx");
        var tree = new DocumentTreeBuilder(doc);
        var sheet = new DocumentSourceMeta(Sheet: "Sa\0les", RowStart: 2, RowEnd: 2);
        var id = tree.Add(new("row", null, new string('a', 511) + "\0Z", SourceMeta: sheet), 0);
        var nodes = tree.Build();
        Assert.Equal("data.xlsx", nodes[0].Title);
        Assert.Equal("Sales", nodes[1].Title);
        Assert.EndsWith("Z", nodes.Single(n => n.Id == id).Title);
        Assert.All(nodes.Skip(1), n => Assert.Equal("Sales", DocumentSourceMeta.Deserialize(n.SourceMetaJson)?.Sheet));
    }

    [Fact]
    public void SpreadsheetValuesAreCleanBeforeCurrencyAndNumberInference()
    {
        var doc = Document();
        doc.Chunks.Add(new DocumentChunk
        {
            DocumentId = doc.Id, NodeId = Guid.NewGuid(), Content = "row",
            SourceMetaJson = DocumentSourceMeta.Serialize(new(Sheet: "Sa\0les", RowStart: 2, RowEnd: 2))
        });
        var sheet = Assert.Single(SpreadsheetProfiles.Create(doc,
            [new("Sa\0les", [new(1, ["Cur\0rency", "Pr\0ice"]), new(2, ["V\0ND", "1.2\u000050"])])]));
        Assert.Equal("Sales", sheet.Name);
        Assert.Equal(["Currency", "Price"], SpreadsheetProfiles.ReadColumns(sheet).Select(c => c.Name));
        var cells = SpreadsheetProfiles.ReadCells(Assert.Single(sheet.Rows));
        Assert.Equal("VND", cells[0].Text);
        Assert.Equal(1250m, cells[1].Number);
    }

    [Theory]
    [InlineData("Xin chào bạn!", true)]
    [InlineData("Hello there!", true)]
    [InlineData("Xin chào bạn, giá bao nhiêu?", false)]
    [InlineData("Hello there, list all documents", false)]
    public void OnlyWholeGreetingsTakeTheShortcut(string text, bool expected)
        => Assert.Equal(expected, RagChatService.IsStandaloneGreeting(text));

    [Theory]
    [InlineData("TaBlE", null)]
    [InlineData(null, "SS4")]
    public void OcrTablesTakePrecedenceOverFiguresAndKeepOneNodePerPage(string? region, string? sheet)
    {
        var tree = new DocumentTreeBuilder(Document());
        var meta = new DocumentSourceMeta(Page: 1, FigureIndex: 9, Sheet: sheet, RegionType: region);
        var segment = new ParsedSegment("row", 1, "9a", IsOcr: true, SourceMeta: meta);
        var id = tree.Add(segment, 5);
        Assert.Equal(id, tree.Add(segment, 6));
        Assert.NotEqual(id, tree.Add(segment with { PageNumber = 2, SourceMeta = meta with { Page = 2 } }, 7));
        var figure = tree.Add(segment with { SourceMeta = new(Page: 1, FigureIndex: 9, RegionType: "figure") }, 8);
        var nodes = tree.Build().ToDictionary(n => n.Id);
        Assert.Equal(DocumentNodeType.Table, nodes[id].NodeType);
        Assert.Equal(DocumentNodeType.Figure, nodes[figure].NodeType);
        Assert.NotEqual(id, figure);
    }

    [Fact]
    public void LegacyTableHasPriorityAndDoesNotExpandIntoAdjacentProse()
    {
        var doc = Document();
        var tree = new DocumentTreeBuilder(doc);
        var prose = tree.Add(new("text", 1, "Body"), 0);
        var meta = new DocumentSourceMeta(Page: 1, FigureIndex: 2, RegionType: "Table");
        var table = tree.Add(new("row", 1, "9a", SourceMeta: meta), 1);
        var nodes = tree.Build().Select(n => n.Id == table ? n with { NodeType = DocumentNodeType.Figure } : n).ToArray();
        RetrievalResult Hit(Guid id, int i) => new(Guid.NewGuid(), doc.Id, doc.FileName, i, $"row {i}", null, 1,
            0, 0, 0, NodeId: id);
        var last = Hit(table, 7);
        var first = Hit(table, 5);
        var middle = Hit(table, 6);
        var outside = Hit(prose, 4);
        var prioritized = DocumentTreeContext.Expand([Hit(prose, 3), last, first], nodes, [outside, middle], 1);
        Assert.Equal([3, 5, 6, 7], prioritized.Select(h => h.ChunkIndex));
        var scoped = DocumentTreeContext.Expand([last], nodes, [outside, first, middle], 8);
        Assert.Equal([5, 6, 7], scoped.Select(h => h.ChunkIndex));
    }

    [Fact]
    public void InventoryNamesAndIdentifiersKeepTheirMatchingBoundaries()
    {
        ScopedSource[] sources = [new(Guid.NewGuid(), "ABC.pdf"), new(Guid.NewGuid(), "BUDGET.xlsx")];
        Assert.True(RagChatService.IsNotebookOverviewQuery("TÓM TẮT CÁC TÀI LIỆU"));
        Assert.False(RagChatService.IsNotebookOverviewQuery("Tóm tắt các file SKU-010 và SKU-020"));
        Assert.False(RagChatService.QueryMentionsSpecificFile("abc", sources));
        Assert.True(RagChatService.QueryMentionsSpecificFile("abc.PDF", sources));
        Assert.True(RagChatService.QueryMentionsSpecificFile("budget", sources));
        Assert.Empty(RagChatService.ExtractDistinctIdentifierQueries("SKU-001 sku-001 2026-12-31"));
        Assert.Equal(["SKU-001", "SKU-002", "SKU-003", "SKU-004", "SKU-005"],
            RagChatService.ExtractDistinctIdentifierQueries("SKU-001 sku-001 SKU-002 SKU-003 SKU-004 SKU-005 SKU-006"));
    }

    [Fact]
    public void ExpansionRequiresAResolvedBranchAndNeverCrossesDocuments()
    {
        var doc = Document();
        var tree = new DocumentTreeBuilder(doc);
        var table = new DocumentBranch("prices", DocumentNodeType.Table, "Prices");
        var row = tree.Add(new("row", null, null, TreePath: [table, new("r", DocumentNodeType.Paragraph, "Row")]), 0);
        var sibling = tree.Add(new("details", null, null, TreePath: [table, new("s", DocumentNodeType.Paragraph, "Details")]), 1);
        var figure = tree.Add(new("chart", null, null, TreePath: [new("f", DocumentNodeType.Figure, "Chart")]), 2);
        var nodes = tree.Build();
        RetrievalResult Hit(Guid node, int index)
            => new(Guid.NewGuid(), doc.Id, doc.FileName, index, "abc", null, 1, 0, 0, 0, NodeId: node);
        var anchor = Hit(row, 0);
        var next = Hit(sibling, 1);
        var other = Hit(figure, 2);
        var wrongDoc = next with { DocumentId = Guid.NewGuid(), ChunkId = Guid.NewGuid() };
        var hits = DocumentTreeContext.Expand([anchor], nodes, [wrongDoc, next, other], 4);
        Assert.Equal([anchor.ChunkId, next.ChunkId], hits.Select(x => x.ChunkId));
        var orphan = nodes.Where(n => n.NodeType != DocumentNodeType.Table).ToArray();
        Assert.Single(DocumentTreeContext.Expand([anchor], orphan, [next], 4));
        Assert.Equal(2, DocumentTreeContext.Expand([Hit(doc.Id, 1)], nodes, [other], 1).Count);
        Assert.Equal(2, DocumentTreeContext.Expand([other], nodes, [next], 1).Count);
        Assert.Single(DocumentTreeContext.Expand([anchor], nodes, [next], 1, tokenBudget: 1));
    }

    [Fact]
    public void CitationsPreserveProofMetadataScoreAvailabilityAndOriginalIndicesAtBothCaps()
    {
        var meta = new DocumentSourceMeta(Page: 7, Bbox: [1, 2, 3, 4], RegionType: "figure");
        var proof = new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "source.pdf", 0, new string('x', 281),
            "Evidence", 7, 0, 0, 0.125, true, 0.75, true, SourceMeta: meta, ContextExcerpt: "Summary", RerankScore: 0.8);
        var hits = Enumerable.Range(0, 140).Select(i => proof with
        {
            ChunkId = Guid.NewGuid(), ChunkIndex = i, VectorRanked = i == 1, LexicalRanked = i == 1
        }).ToArray();
        var citations = RagChatService.BuildCitations(hits);
        Assert.Equal(Enumerable.Range(1, 140), citations.Select(c => c.Index));
        Assert.Equal(hits.Select(h => h.ChunkId), citations.Select(c => c.ChunkId));
        var first = citations[0];
        Assert.Equal(new string('x', 280) + "...", first.Snippet);
        Assert.Equal(7, first.PageNumber);
        Assert.Equal(meta, first.SourceMeta);
        Assert.Equal(0.125, first.Score);
        Assert.Equal(0.8, first.RerankScore);
        Assert.True(first.IsOcr && first.NeedsReview);
        Assert.Equal(0.75, first.OcrConfidence);
        Assert.Null(first.VectorScore);
        Assert.Null(first.LexicalScore);
        Assert.Equal(0, citations[1].VectorScore);
        Assert.Equal(0, citations[1].LexicalScore);
        var boundary = RagChatService.BuildCitations([proof with { Content = new string('x', 280) }]);
        Assert.Equal(280, Assert.Single(boundary).Snippet.Length);

        var first24 = citations.Take(24).ToArray();
        Assert.Equal(first24, RagChatService.SelectPersistedCitations("[24]", first24));
        var at25 = RagChatService.SelectPersistedCitations("[25] [25] [0] [26]", citations.Take(25).ToArray());
        Assert.Equal(Enumerable.Range(1, 23).Append(25), at25.Select(c => c.Index));
        Assert.Equal(first24, RagChatService.SelectPersistedCitations("", citations));
        var saved = RagChatService.SelectPersistedCitations("[43] [39] [43] [141]", citations);
        Assert.Equal(Enumerable.Range(1, 22).Concat([39, 43]), saved.Select(c => c.Index));
        var allCited = string.Join(" ", citations.Reverse().Select(c => $"[{c.Index}]"));
        Assert.Equal(Enumerable.Range(1, 128),
            RagChatService.SelectPersistedCitations(allCited, citations).Select(c => c.Index));
    }

    [Theory]
    [InlineData("VND", true)]
    [InlineData("JPY", true)]
    [InlineData("KRW", false)] // The current FX currency list excludes KRW.
    public void SheetCurrencyDisambiguatesGroupedDotsButKeepsUsDecimalsAndCellTypes(string currency, bool grouped)
    {
        var doc = Document("prices.xlsx");
        var node = Guid.NewGuid();
        doc.Chunks.Add(new DocumentChunk
        {
            DocumentId = doc.Id, NodeId = node, Content = "data",
            SourceMetaJson = DocumentSourceMeta.Serialize(new(Sheet: "Prices", RowStart: 2, RowEnd: 3))
        });
        var sheet = Assert.Single(SpreadsheetProfiles.Create(doc, [new("Prices", [
            new(1, ["CCY", "Amount", "Rate", "Available", "Note", "Empty"]),
            new(2, [currency, "1.2\u000050", "1.250", " True ", "12", " "]),
            new(3, [currency, "(2.500)", "-1,234.56", "false", "pending"])])]));

        Assert.Equal(1.250m, SpreadsheetProfiles.ParseCell("1.2\u000050").Number);
        Assert.Equal(1250m, SpreadsheetProfiles.ParseCell("1.250 VND").Number);
        Assert.Equal(1250000m, SpreadsheetProfiles.ParseCell("1.250.000").Number);
        Assert.Equal([SpreadsheetValueType.Text, SpreadsheetValueType.Number, SpreadsheetValueType.Number,
            SpreadsheetValueType.Boolean, SpreadsheetValueType.Mixed, SpreadsheetValueType.Empty],
            SpreadsheetProfiles.ReadColumns(sheet).Select(column => column.Type));
        Assert.Equal([2, 3], sheet.Rows.Select(row => row.RowNumber));
        Assert.All(sheet.Rows, row => Assert.Equal(node, row.NodeId));
        var first = SpreadsheetProfiles.ReadCells(sheet.Rows.First());
        var last = SpreadsheetProfiles.ReadCells(sheet.Rows.Last());
        Assert.Equal(new SpreadsheetCell("1.250", grouped ? 1250m : 1.250m, null), first[1]);
        Assert.Equal(1.250m, first[2].Number);
        Assert.True(first[3].Boolean);
        Assert.Equal(grouped ? -2500m : -2.500m, last[1].Number);
        Assert.Equal(-1234.56m, last[2].Number);
        Assert.False(last[3].Boolean);
        Assert.Equal(new SpreadsheetCell(null, null, null), first[5]);
        Assert.Equal(first[5], last[5]);
    }
}
