using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class OcrTableSheetExtractorTests
{
    [Theory]
    [InlineData("<table><tr><th>Mục</th><th>Giá</th></tr><tr><td>Cũ</td><td><del>1.850.000.000</del></td></tr><tr><td>Mới</td><td>1.620.000.000</td></tr></table>")]
    [InlineData("| Mục | Giá |\n| --- | --- |\n| SUPERSEDED | 1.850.000.000 |\n| Mới | 1.620.000.000 |")]
    public void SupersededAmount_HistoryRemainsInProseButIsExcludedFromNumericCells(string table)
    {
        var result = OcrTableSheetExtractor.ExtractAndBind([new ParsedSegment(table, 1, "Quote", IsOcr: true)]);
        Assert.Contains("1.850.000.000", Assert.Single(result.Segments).Text);
        var sheet = Assert.Single(result.Sheets);
        Assert.DoesNotContain(sheet.Rows, r => r.Cells.Any(cell => cell.Contains("1.850.000.000")));
        Assert.Contains(sheet.Rows, r => r.Cells.Contains("1.620.000.000"));
    }

    [Fact]
    public void ExtractAndBind_HtmlTableSegment_CreatesParsedSheetAndBindsSourceMeta()
    {
        const string html = """
            <table>
              <thead>
                <tr><th>Sản phẩm</th><th>Nhà cung cấp</th><th>Thành tiền</th></tr>
              </thead>
              <tbody>
                <tr><td>Máy chủ A</td><td>Vendor 1</td><td>1.250.000 đ</td></tr>
                <tr><td>Thiết bị B</td><td>Vendor 1</td><td>$1,500.50</td></tr>
              </tbody>
            </table>
            """;

        var meta = new DocumentSourceMeta(Page: 3, ExtractionMethod: DocumentTextPostProcessor.LayoutOcr, RegionType: "table");
        var segment = new ParsedSegment(html, PageNumber: 3, SectionTitle: "Báo giá thiết bị", IsOcr: true, OcrConfidence: 0.92, SourceMeta: meta);

        var result = OcrTableSheetExtractor.ExtractAndBind([segment]);

        var sheet = Assert.Single(result.Sheets);
        Assert.Equal("Báo giá thiết bị", sheet.Name);
        Assert.Equal(3, sheet.Rows.Count);
        Assert.Equal(["Sản phẩm", "Nhà cung cấp", "Thành tiền"], sheet.Rows[0].Cells);
        Assert.Equal(1, sheet.Rows[0].RowNumber);
        Assert.Equal(2, sheet.Rows[1].RowNumber);
        Assert.Equal(3, sheet.Rows[2].RowNumber);

        var bound = Assert.Single(result.Segments);
        Assert.Equal(sheet.Name, bound.SourceMeta?.Sheet);
        Assert.Equal(2, bound.SourceMeta?.RowStart);
        Assert.Equal(3, bound.SourceMeta?.RowEnd);
        Assert.Equal(3, bound.SourceMeta?.Page);
        Assert.Equal(DocumentTextPostProcessor.LayoutOcr, bound.SourceMeta?.ExtractionMethod);

        var doc = BuildDocWithChunks(result.Segments);
        var profile = Assert.Single(SpreadsheetProfiles.Create(doc, result.Sheets));
        var columns = SpreadsheetProfiles.ReadColumns(profile);
        Assert.Equal(SpreadsheetValueType.Number, columns[2].Type);
        var row1Cells = SpreadsheetProfiles.ReadCells(profile.Rows[0]);
        var row2Cells = SpreadsheetProfiles.ReadCells(profile.Rows[1]);
        Assert.Equal(1_250_000m, row1Cells[2].Number);
        Assert.Equal(1_500.50m, row2Cells[2].Number);
    }

    [Fact]
    public void ExtractAndBind_FencedHtmlAndMarkdownTables_CreatesDistinctSheets()
    {
        const string fencedHtml = """
            ```html
            <table>
              <tr><th>Item</th><th>Qty</th></tr>
              <tr><td>Cable</td><td>10</td></tr>
            </table>
            ```
            """;

        const string markdownTable = """
            | Item | Price |
            | --- | ---: |
            | **Switch** | 25,000,000 VND |
            | Router | 12,500,000 VND |
            """;

        var segments = new[]
        {
            new ParsedSegment(fencedHtml, PageNumber: 1, SectionTitle: "Báo giá", IsOcr: true),
            new ParsedSegment(markdownTable, PageNumber: 2, SectionTitle: "Báo giá", IsOcr: true)
        };

        var result = OcrTableSheetExtractor.ExtractAndBind(segments);

        Assert.Equal(2, result.Sheets.Count);
        Assert.Equal("Báo giá", result.Sheets[0].Name);
        Assert.Equal("Báo giá (2)", result.Sheets[1].Name);
        Assert.Equal("Switch", result.Sheets[1].Rows[1].Cells[0]);
        Assert.Equal("25,000,000 VND", result.Sheets[1].Rows[1].Cells[1]);
    }

    [Fact]
    public void ExtractAndBind_CrossPageLinkedTables_MergesRowsAndDeduplicatesRepeatedHeader()
    {
        const string page4Html = """
            <table>
              <tr><th>Hạng mục</th><th>Đơn vị</th><th>Giá</th></tr>
              <tr><td>Hạng mục 1</td><td>Bộ</td><td>1000000</td></tr>
              <tr><td>Hạng mục 2</td><td>Bộ</td><td>2000000</td></tr>
            </table>
            """;

        const string page5Html = """
            <table>
              <tr><th>Hạng mục</th><th>Đơn vị</th><th>Giá</th></tr>
              <tr><td>Hạng mục 3</td><td>Bộ</td><td>3000000</td></tr>
              <tr><td>Hạng mục 4</td><td>Bộ</td><td>4000000</td></tr>
            </table>
            """;

        var linked = DocumentTextPostProcessor.LinkCrossPageTables([
            new ParsedSegment(page4Html, PageNumber: 4, SectionTitle: "Page 4 — table", IsOcr: true, SourceMeta: new DocumentSourceMeta(Page: 4)),
            new ParsedSegment(page5Html, PageNumber: 5, SectionTitle: "Page 5 — table", IsOcr: true, SourceMeta: new DocumentSourceMeta(Page: 5))
        ]);

        var result = OcrTableSheetExtractor.ExtractAndBind(linked);

        var sheet = Assert.Single(result.Sheets);
        Assert.Equal(5, sheet.Rows.Count); // 1 header + 4 data rows (repeated header on page 5 removed)
        Assert.Equal(2, result.Segments[0].SourceMeta?.RowStart);
        Assert.Equal(3, result.Segments[0].SourceMeta?.RowEnd);
        Assert.Equal(4, result.Segments[1].SourceMeta?.RowStart);
        Assert.Equal(5, result.Segments[1].SourceMeta?.RowEnd);
        Assert.Equal(sheet.Name, result.Segments[0].SourceMeta?.Sheet);
        Assert.Equal(sheet.Name, result.Segments[1].SourceMeta?.Sheet);

        var doc = BuildDocWithChunks(result.Segments);
        var profile = Assert.Single(SpreadsheetProfiles.Create(doc, result.Sheets));
        Assert.Equal(4, profile.Rows.Count);
        Assert.Equal(doc.Chunks[0].NodeId, profile.Rows[0].NodeId);
        Assert.Equal(doc.Chunks[0].NodeId, profile.Rows[1].NodeId);
        Assert.Equal(doc.Chunks[1].NodeId, profile.Rows[2].NodeId);
        Assert.Equal(doc.Chunks[1].NodeId, profile.Rows[3].NodeId);
    }

    [Fact]
    public void ExtractAndBind_CrossPageLinkedTables_WithDocumentTreeBuilder_PreservesPerPageNodesAndRowRanges()
    {
        const string page4Html = """
            <table>
              <tr><th>SKU</th><th>List Price</th></tr>
              <tr><td>100-3189</td><td>2.79</td></tr>
              <tr><td>100-3190</td><td>3.83</td></tr>
            </table>
            """;

        const string page5Html = """
            <table>
              <tr><th>SKU</th><th>List Price</th></tr>
              <tr><td>100-3191</td><td>13.33</td></tr>
              <tr><td>100-3192</td><td>22.65</td></tr>
            </table>
            """;

        var linked = DocumentTextPostProcessor.LinkCrossPageTables([
            new ParsedSegment(page4Html, PageNumber: 4, SectionTitle: "Page 4 — table", IsOcr: true,
                SourceMeta: new DocumentSourceMeta(Page: 4, Bbox: [10, 20, 30, 40], RegionType: "table")),
            new ParsedSegment(page5Html, PageNumber: 5, SectionTitle: "Page 5 — table", IsOcr: true,
                SourceMeta: new DocumentSourceMeta(Page: 5, Bbox: [50, 60, 70, 80], RegionType: "table"))
        ]);

        var result = OcrTableSheetExtractor.ExtractAndBind(linked);
        var doc = new KnowledgeDocument
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            NotebookId = Guid.NewGuid(),
            FileName = "tigre.pdf",
            ContentType = "application/pdf",
            ContentHash = "hash-tigre",
            Status = DocumentStatus.Indexed
        };
        var builder = new DocumentTreeBuilder(doc);
        for (var i = 0; i < result.Segments.Count; i++)
        {
            var seg = result.Segments[i];
            var nodeId = builder.Add(seg, i);
            doc.Chunks.Add(new DocumentChunk
            {
                Id = Guid.NewGuid(),
                DocumentId = doc.Id,
                ChunkIndex = i,
                NodeId = nodeId,
                Content = seg.Text,
                PageNumber = seg.PageNumber,
                SectionTitle = seg.SectionTitle,
                IsOcr = seg.IsOcr,
                SourceMetaJson = DocumentSourceMeta.Serialize(seg.SourceMeta)
            });
        }
        doc.Nodes.AddRange(builder.Build());

        var profile = Assert.Single(SpreadsheetProfiles.Create(doc, result.Sheets));
        Assert.Equal(4, profile.Rows.Count);
        Assert.Equal(doc.Chunks[0].NodeId, profile.Rows[0].NodeId);
        Assert.Equal(doc.Chunks[1].NodeId, profile.Rows[2].NodeId);
        Assert.NotEqual(doc.Chunks[0].NodeId, doc.Chunks[1].NodeId);
        Assert.Contains(doc.Nodes, n => n.NodeType == DocumentNodeType.Table && n.Depth == 1);
    }

    [Theory]
    [InlineData("<table><tr><th>A</th><th>B</th></tr><tr><td rowspan=\"2\">X</td><td>1</td></tr><tr><td>2</td></tr></table>")]
    [InlineData("<table><tr><th>A</th><th>B</th></tr><tr><td><table><tr><td>nested</td></tr></table></td><td>1</td></tr></table>")]
    [InlineData("<table><tr><th>A</th><th>B</th></tr><tr><td colspan=\"2\">Merged</td></tr></table>")]
    public void ExtractAndBind_ComplexOrMalformedTable_SkipsSheetAndPreservesHtmlChunk(string html)
    {
        var segment = new ParsedSegment(html, PageNumber: 2, SectionTitle: "Complex Table", IsOcr: true,
            SourceMeta: new DocumentSourceMeta(Page: 2));

        var result = OcrTableSheetExtractor.ExtractAndBind([segment]);

        Assert.Empty(result.Sheets);
        var unchanged = Assert.Single(result.Segments);
        Assert.Equal(html, unchanged.Text);
        Assert.Null(unchanged.SourceMeta?.Sheet);
    }

    [Fact]
    public void ExtractAndBind_TitleBannerRowWithFullColspan_PromotesSecondRowAsHeader()
    {
        const string html = """
            <table>
              <tr><th colspan="3">BẢNG BÁO GIÁ Q4/2026</th></tr>
              <tr><th>Mã</th><th>Tên</th><th>Giá</th></tr>
              <tr><td>SP01</td><td>Laptop</td><td>20,000,000</td></tr>
            </table>
            """;

        var segment = new ParsedSegment(html, PageNumber: 1, SectionTitle: "Page 1 — table", IsOcr: true);
        var result = OcrTableSheetExtractor.ExtractAndBind([segment]);

        var sheet = Assert.Single(result.Sheets);
        Assert.Equal(2, sheet.Rows.Count);
        Assert.Equal(["Mã", "Tên", "Giá"], sheet.Rows[0].Cells);
        Assert.Equal(["SP01", "Laptop", "20,000,000"], sheet.Rows[1].Cells);
    }

    [Fact]
    public async Task EndToEnd_PdfOcrTableWithStructuredTableQueryService_ComputesExactSum()
    {
        const string html = """
            <table>
              <tr><th>Nhà cung cấp</th><th>Thành tiền</th></tr>
              <tr><td>Alpha</td><td>1.500.000 đ</td></tr>
              <tr><td>Alpha</td><td>2.500.000 đ</td></tr>
              <tr><td>Beta</td><td>3.000.000 đ</td></tr>
            </table>
            """;

        var segment = new ParsedSegment(html, PageNumber: 2, SectionTitle: "Báo giá PDF", IsOcr: true,
            SourceMeta: new DocumentSourceMeta(Page: 2));
        var extracted = OcrTableSheetExtractor.ExtractAndBind([segment]);
        var doc = BuildDocWithChunks(extracted.Segments);
        var profile = Assert.Single(SpreadsheetProfiles.Create(doc, extracted.Sheets));

        var chunk = doc.Chunks[0];
        var evidence = new RetrievalResult(
            chunk.Id, doc.Id, doc.FileName, 0, chunk.Content, chunk.SectionTitle, chunk.PageNumber,
            1, 0, 0, NodeId: chunk.NodeId, SourceMeta: extracted.Segments[0].SourceMeta);

        var scope = new RetrievalScope(doc.NotebookId, doc.Id, [doc.Id], null);
        var store = new InMemoryTableStore(new TableSelection(
            HasSpreadsheets: true,
            ExceedsBudget: false,
            Sheets: [new TableSheetEvidence(profile, doc.FileName, profile.Rows, [evidence])]));

        var service = new StructuredTableQueryService(store);
        var answer = await service.TryAnswerAsync("Tổng Thành tiền theo Nhà cung cấp", scope);

        Assert.NotNull(answer);
        Assert.Contains("Alpha: SUM(Thành tiền) = 4000000", answer!.Text, StringComparison.Ordinal);
        Assert.Contains("Beta: SUM(Thành tiền) = 3000000", answer.Text, StringComparison.Ordinal);
        Assert.Single(answer.Evidence);
    }

    [Theory]
    [InlineData("$1,250.50", 1250.50)]
    [InlineData("1.250.000 đ", 1250000)]
    [InlineData("1.250.000,50 VND", 1250000.50)]
    [InlineData("($450.00)", -450)]
    [InlineData("-$10.50", -10.50)]
    [InlineData("US$10", 10)]
    [InlineData("10 VNĐ", 10)]
    [InlineData("S$25.50", 25.50)]
    [InlineData("CA$100", 100)]
    [InlineData("A$50", 50)]
    [InlineData("15%", 15)]
    [InlineData("25,000,000 USD", 25000000)]
    public void ParseCell_NormalizesCurrencyAndThousands(string raw, double expected)
    {
        var cell = SpreadsheetProfiles.ParseCell(raw);
        Assert.Equal(raw.Trim(), cell.Text);
        Assert.Equal((decimal)expected, cell.Number);
    }

    [Fact]
    public void SpreadsheetProfiles_Create_InfersDotThousandsForVndAndGroupedColumn()
    {
        var doc = new KnowledgeDocument
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            NotebookId = Guid.NewGuid(),
            FileName = "vnd-quote.xlsx",
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ContentHash = "hash-vnd",
            Status = DocumentStatus.Indexed
        };
        var node = Guid.NewGuid();
        doc.Chunks.Add(new DocumentChunk
        {
            DocumentId = doc.Id,
            NodeId = node,
            Content = "Quote",
            SourceMetaJson = DocumentSourceMeta.Serialize(new DocumentSourceMeta(Sheet: "Quote", RowStart: 2, RowEnd: 3))
        });

        var sheets = new[]
        {
            new ParsedSheet("Quote",
            [
                new ParsedTableRow(1, ["Item", "Price", "Currency", "GroupedNoCurrency"]),
                new ParsedTableRow(2, ["A", "1.250.000", "VND", "1.250.000"]),
                new ParsedTableRow(3, ["B", "500.000", "VND", "500.000"])
            ])
        };

        var profile = Assert.Single(SpreadsheetProfiles.Create(doc, sheets));
        Assert.Equal(1_250_000m, SpreadsheetProfiles.ReadCells(profile.Rows[0])[1].Number);
        Assert.Equal(500_000m, SpreadsheetProfiles.ReadCells(profile.Rows[1])[1].Number);
        Assert.Equal(500_000m, SpreadsheetProfiles.ReadCells(profile.Rows[1])[3].Number);
    }

    [Fact]
    public void SpreadsheetProfiles_Create_HandlesMixedOcrTextAndTableOnSamePage()
    {
        var doc = new KnowledgeDocument
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            NotebookId = Guid.NewGuid(),
            FileName = "mixed-ocr.pdf",
            ContentType = "application/pdf",
            ContentHash = "hash-mixed",
            Status = DocumentStatus.Indexed
        };
        var textSeg = new ParsedSegment("Intro paragraph on page 1.", PageNumber: 1, SectionTitle: "Intro", IsOcr: true,
            SourceMeta: new DocumentSourceMeta(Page: 1));
        var tableMeta = new DocumentSourceMeta(Page: 1, Sheet: "Page 1 Table 1", RowStart: 1, RowEnd: 2);
        var tableSeg = new ParsedSegment("| Item | Price |\n| --- | --- |\n| Bolt | 100 |", PageNumber: 1, SectionTitle: "Page 1 Table 1", IsOcr: true,
            SourceMeta: tableMeta);

        var tree = new DocumentTreeBuilder(doc);
        var textNode = tree.Add(textSeg, 0);
        var tableNode = tree.Add(tableSeg, 1);
        Assert.NotEqual(textNode, tableNode);

        doc.Chunks.Add(new DocumentChunk
        {
            DocumentId = doc.Id,
            NodeId = textNode,
            ChunkIndex = 0,
            Content = textSeg.Text,
            SourceMetaJson = DocumentSourceMeta.Serialize(textSeg.SourceMeta)
        });
        doc.Chunks.Add(new DocumentChunk
        {
            DocumentId = doc.Id,
            NodeId = tableNode,
            ChunkIndex = 1,
            Content = tableSeg.Text,
            SourceMetaJson = DocumentSourceMeta.Serialize(tableMeta)
        });

        var sheets = new[]
        {
            new ParsedSheet("Page 1 Table 1",
            [
                new ParsedTableRow(1, ["Item", "Price"]),
                new ParsedTableRow(2, ["Bolt", "100"])
            ])
        };

        var profile = Assert.Single(SpreadsheetProfiles.Create(doc, sheets));
        Assert.Single(profile.Rows);
        Assert.Equal(tableNode, profile.Rows[0].NodeId);
    }

    [Theory]
    [InlineData("2026-12-29")]
    [InlineData("12/05/2026")]
    [InlineData("192.168.1.1")]
    [InlineData("INV-2026-001")]
    [InlineData("v3.1.2")]
    public void ParseCell_DoesNotMisparseDatesOrIdentifiersAsNumbers(string raw)
    {
        var cell = SpreadsheetProfiles.ParseCell(raw);
        Assert.Equal(raw, cell.Text);
        Assert.Null(cell.Number);
    }

    private static KnowledgeDocument BuildDocWithChunks(IReadOnlyList<ParsedSegment> segments)
    {
        var doc = new KnowledgeDocument
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            NotebookId = Guid.NewGuid(),
            FileName = "bao-gia.pdf",
            ContentType = "application/pdf",
            ContentHash = "hash-pdf",
            Status = DocumentStatus.Indexed
        };

        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            doc.Chunks.Add(new DocumentChunk
            {
                Id = Guid.NewGuid(),
                DocumentId = doc.Id,
                ChunkIndex = i,
                NodeId = Guid.NewGuid(),
                Content = seg.Text,
                PageNumber = seg.PageNumber,
                SectionTitle = seg.SectionTitle,
                IsOcr = seg.IsOcr,
                SourceMetaJson = DocumentSourceMeta.Serialize(seg.SourceMeta)
            });
        }

        return doc;
    }

    private sealed class InMemoryTableStore(TableSelection selection) : IStructuredTableStore
    {
        public Task<SheetPreview?> ReadSheetPreviewAsync(Guid documentId, string? sheet, int firstRow, int rowLimit,
            CancellationToken ct = default)
            => Task.FromResult<SheetPreview?>(null);

        public Task<TableSelection> ReadTablesAsync(RetrievalScope scope, int rowBudget, CancellationToken ct = default)
            => Task.FromResult(selection);
    }
}
