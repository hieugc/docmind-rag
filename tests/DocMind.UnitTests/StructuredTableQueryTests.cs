using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class StructuredTableQueryTests
{
    [Theory]
    [InlineData("What is the total Sales by Country?")]
    [InlineData("Calculate the total Sales by Country in Sheet1.")]
    [InlineData("Tổng Sales theo Country")]
    public async Task TryAnswerAsync_NaturalLanguageSalesByCountry_ReturnsExactDeterministicTotals(string query)
    {
        var store = CreateSalesTableStore(out var scope);
        var service = new StructuredTableQueryService(store);

        var answer = await service.TryAnswerAsync(query, scope);

        Assert.NotNull(answer);
        Assert.Contains("Canada: SUM(Sales) = 350", answer!.Text, StringComparison.Ordinal);
        Assert.Contains("Germany: SUM(Sales) = 150", answer.Text, StringComparison.Ordinal);
        Assert.NotEmpty(answer.Evidence);
    }

    [Fact]
    public async Task TryAnswerAsync_AverageSalesPerSegment_ReturnsExactDeterministicAverage()
    {
        var store = CreateSalesTableStore(out var scope);
        var service = new StructuredTableQueryService(store);

        var answer = await service.TryAnswerAsync("What is the average Sales per Segment?", scope);

        Assert.NotNull(answer);
        Assert.Contains("Government: AVG(Sales) = 175", answer!.Text, StringComparison.Ordinal);
        Assert.Contains("Enterprise: AVG(Sales) = 150", answer.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryAnswerAsync_UnrelatedProseWithoutSchemaMatch_FallsBackToNull()
    {
        var store = CreateSalesTableStore(out var scope);
        var translator = new StubTranslator(null);
        var service = new StructuredTableQueryService(store, translator);

        var answer = await service.TryAnswerAsync(
            "What is the maximum clock frequency of the STM32H743 microcontroller Cortex-M7 core?",
            scope);

        Assert.Null(answer);
        Assert.Equal(1, translator.CallCount);
    }

    [Fact]
    public async Task TryAnswerAsync_SynonymAndFilteredNaturalQuery_UsesTranslatorAndExecutesDeterministically()
    {
        var store = CreateSalesTableStore(out var scope);
        var translator = new StubTranslator(new TableQueryPlan(
            Operation: "sum",
            Column: "Sales",
            Sheet: "Sheet1",
            GroupBy: "Segment",
            Filters: [new TableFilterPlan("Country", "=", "Canada")]));
        var service = new StructuredTableQueryService(store, translator);

        var answer = await service.TryAnswerAsync("What was the total revenue per segment for Canada?", scope);

        Assert.NotNull(answer);
        Assert.Contains("Government: SUM(Sales) = 350", answer!.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Germany", answer.Text, StringComparison.Ordinal);
        Assert.Equal(1, translator.CallCount);
    }

    [Theory]
    [InlineData("median", "Sales")]
    [InlineData("sum", "NonExistentColumn")]
    public async Task TryAnswerAsync_InvalidTranslatedPlan_ReturnsNullSafelyForRagFallback(string op, string column)
    {
        var store = CreateSalesTableStore(out var scope);
        var translator = new StubTranslator(new TableQueryPlan(op, column, "Sheet1"));
        var service = new StructuredTableQueryService(store, translator);

        var answer = await service.TryAnswerAsync("Calculate total revenue", scope);

        Assert.Null(answer);
    }

    [Fact]
    public async Task TryAnswerAsync_DirectSchemaMatch_DoesNotCallTranslator()
    {
        var store = CreateSalesTableStore(out var scope);
        var translator = new StubTranslator(null);
        var service = new StructuredTableQueryService(store, translator);

        var answer = await service.TryAnswerAsync("What is the total Sales by Country?", scope);

        Assert.NotNull(answer);
        Assert.Equal(0, translator.CallCount);
    }

    [Theory]
    [InlineData("USD", "item", "exclusive", "1", "EUR", "item", "exclusive")]
    [InlineData("USD", "box", "exclusive", "1", "USD", "item", "exclusive")]
    [InlineData("USD", "item", "inclusive", "1", "USD", "item", "exclusive")]
    [InlineData("$", "item", "exclusive", "1", "USD", "item", "exclusive")]
    [InlineData("USD", "box", "exclusive", "1000", "USD", "item", "exclusive")]
    public async Task QuoteCompatibility_PreservesThreeSourcesWithoutMixingIncompatiblePrices(
        string currency, string unit, string vat, string scale, string pdfCurrency, string pdfUnit, string pdfVat)
    {
        var notebook = Guid.NewGuid();
        var first = Quote("first.xlsx", ["001", "10", currency, unit, vat, scale]);
        var second = Quote("second.xlsx", ["001", "-5", "USD", "item", "exclusive", "1"]);
        var pdf = Quote("third.pdf", ["001", "3", pdfCurrency, pdfUnit, pdfVat, "1"], 5);
        var service = new StructuredTableQueryService(new FakeStructuredTableStore(new(true, false, [first, second, pdf])));
        var scope = new RetrievalScope(notebook, null, [first.Profile.DocumentId, second.Profile.DocumentId, pdf.Profile.DocumentId], null);
        var answer = await service.TryAnswerAsync("SUM(Price)", scope);
        Assert.NotNull(answer);
        var blocks = answer.Text.Split("Combined by matching", StringSplitOptions.None);
        Assert.DoesNotContain("Combined:", answer.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("SUM(Price) = 8 ", answer.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("SUM(Price) = 9998 ", answer.Text, StringComparison.Ordinal);
        Assert.Contains($"first.xlsx\nQuote · row 2: SKU 001; original 10 {currency}; unit {unit}; VAT {vat}; scale {scale}.", blocks[0], StringComparison.Ordinal);
        Assert.Contains("second.xlsx\nQuote · row 2: SKU 001; original -5 USD; unit item; VAT exclusive; scale 1.", blocks[0], StringComparison.Ordinal);
        Assert.Contains($"third.pdf\nQuote · row 2: SKU 001; original 3 {pdfCurrency}; unit {pdfUnit}; VAT {pdfVat}; scale 1.", blocks[0], StringComparison.Ordinal);
        Assert.Equal(2, blocks.Length);
        var expected = (currency, unit, vat, scale, pdfCurrency) switch
        {
            ("USD", "box", "exclusive", "1000", _) => new[] { "SUM(Price) = 10000 · 001 · USD/box · VAT exclusive", "SUM(Price) = -2 · 001 · USD/item · VAT exclusive" },
            ("USD", "item", "exclusive", _, "EUR") => new[] { "SUM(Price) = 5 · 001 · USD/item · VAT exclusive", "SUM(Price) = 3 · 001 · EUR/item · VAT exclusive" },
            ("USD", "box", _, _, _) => new[] { "SUM(Price) = 10 · 001 · USD/box · VAT exclusive", "SUM(Price) = -2 · 001 · USD/item · VAT exclusive" },
            ("USD", "item", "inclusive", _, _) => new[] { "SUM(Price) = 10 · 001 · USD/item · VAT inclusive", "SUM(Price) = -2 · 001 · USD/item · VAT exclusive" },
            _ => new[] { "SUM(Price) = -2 · 001 · USD/item · VAT exclusive" }
        };
        Assert.Equal(expected, blocks[1].Split('\n').Where(line => line.StartsWith("SUM(", StringComparison.Ordinal)));
        Assert.Equal(3, answer.Evidence.Select(hit => hit.DocumentId).Distinct().Count());
        var citedPdf = answer.Evidence.Single(hit => hit.DocumentId == pdf.Profile.DocumentId).SourceMeta!;
        Assert.Equal(5, citedPdf.Page);
        Assert.Equal(new double[] { 10, 20, 30, 40 }, citedPdf.Bbox);

        TableSheetEvidence Quote(string file, string[] values, int? page = null)
        {
            var doc = new KnowledgeDocument
            {
                Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), NotebookId = notebook, FileName = file,
                ContentType = page.HasValue ? "application/pdf" : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                ContentHash = file, Status = DocumentStatus.Indexed
            };
            var node = Guid.NewGuid();
            var meta = new DocumentSourceMeta(Sheet: "Quote", RowStart: 2, RowEnd: 2, Page: page,
                Bbox: page.HasValue ? [10, 20, 30, 40] : null);
            var chunk = new DocumentChunk { DocumentId = doc.Id, NodeId = node, Content = "Quote", SourceMetaJson = DocumentSourceMeta.Serialize(meta) };
            doc.Chunks.Add(chunk);
            var sheet = Assert.Single(SpreadsheetProfiles.Create(doc, [new ParsedSheet("Quote",
                [new ParsedTableRow(1, ["SKU", "Price", "Currency", "Unit", "VAT Basis", "Scale"]), new ParsedTableRow(2, values)])]));
            return new TableSheetEvidence(sheet, file, sheet.Rows,
                [new(chunk.Id, doc.Id, file, 0, "Quote", "Quote", page, 0, 0, 0, NodeId: node, SourceMeta: meta)]);
        }
    }

    [Theory]
    [InlineData("US$10", "USD", true)]
    [InlineData("US$10", "CAD", false)]
    [InlineData("10 VNĐ", "VND", true)]
    [InlineData("10₫", "VND", true)]
    [InlineData("€10", "USD", false)]
    [InlineData("€10", "EUR", true)]
    [InlineData("$10", "USD", true)]
    [InlineData("$10", "CAD", true)]
    [InlineData("$10", "AUD", true)]
    [InlineData("$10", "SGD", true)]
    [InlineData("$10", "VND", false)]
    [InlineData("-10.25", "USD", true)]
    [InlineData("-US$10.25", "USD", true)]
    [InlineData("1.5E+06", "USD", true)]
    [InlineData("10 đồng", "VND", true)]
    [InlineData("", "USD", true)]
    public void CurrencyMatchesAmount_ChecksOnlyTheCurrencyHint(string amount, string currency, bool expected)
    {
        Assert.Equal(expected, StructuredTableQueryService.CurrencyMatchesAmount(amount, currency));
    }

    [Fact]
    public async Task QuotePriceWithMissingRawText_IsExcludedEvenWhenStoredNumberExists()
    {
        var doc = new KnowledgeDocument
        {
            Id = Guid.NewGuid(), FileName = "quote.xlsx", ContentType = "test", ContentHash = "quote"
        };
        var node = Guid.NewGuid();
        var meta = new DocumentSourceMeta(Sheet: "Quote", RowStart: 2, RowEnd: 2);
        var chunk = new DocumentChunk
        {
            DocumentId = doc.Id, NodeId = node, Content = "Quote", SourceMetaJson = DocumentSourceMeta.Serialize(meta)
        };
        doc.Chunks.Add(chunk);
        var sheet = Assert.Single(SpreadsheetProfiles.Create(doc, [new ParsedSheet("Quote",
            [new ParsedTableRow(1, ["SKU", "Price", "Currency", "Unit", "VAT Basis", "Scale"]),
             new ParsedTableRow(2, ["001", "10", "USD", "item", "exclusive", "1"])])]));
        var row = new SpreadsheetRow
        {
            SheetId = sheet.Id, RowNumber = 2, NodeId = node,
            CellsJson = """
                [{"text":"001"},{"text":null,"number":10},{"text":"USD"},
                {"text":"item"},{"text":"exclusive"},{"text":"1","number":1}]
                """
        };
        var quote = new TableSheetEvidence(sheet, doc.FileName, [row],
            [new(chunk.Id, doc.Id, doc.FileName, 0, "Quote", "Quote", null, 0, 0, 0, NodeId: node, SourceMeta: meta)]);
        var service = new StructuredTableQueryService(new FakeStructuredTableStore(new(true, false, [quote])));

        var result = await service.TryAnswerAsync("SUM(Price)", new(null, null, [doc.Id], null));

        Assert.NotNull(result);
        Assert.Contains("original missing USD", result.Text);
        Assert.Contains("Incomplete coverage: 1 row(s) excluded", result.Text);
        Assert.DoesNotContain("SUM(Price) =", result.Text);
        Assert.Single(result.Evidence);
    }

    [Fact]
    public async Task Quotes_ExplicitFxWithPriceAliasesAndAuxiliarySheet_SkipsNonPriceAndResolvesAliases()
    {
        var rates = new FixedRateStore(new ExchangeRate
        {
            BaseCurrency = "USD", QuoteCurrency = "VND", Rate = 25000m,
            EffectiveDate = new DateOnly(2026, 12, 29), Source = "test bulletin",
            CreatedAtUtc = DateTimeOffset.UnixEpoch
        });
        var toc = BuildSheet("canplas_price_list.pdf", "TOC",
            ["TABLE OF CONTENTS", "Page"], [["Tees", "3"]]);
        var tigre = BuildSheet("tigre_100-3189.pdf", "Page 1 — table",
            ["SKU", "List Price", "Currency", "Unit", "VAT Basis", "Scale"],
            [["100-3190", "3.83", "USD", "item", "exclusive", "1"]]);
        var canplas = BuildSheet("canplas_price_list.pdf", "Page 3 — table",
            ["SKU", "PRICE EACH", "Currency", "Unit", "VAT Basis", "Scale"],
            [["202152", "30.10", "USD", "item", "exclusive", "1"]]);

        var service = new StructuredTableQueryService(
            new FakeStructuredTableStore(new(true, false, [toc, tigre, canplas])),
            currencyConversion: new QuoteCurrencyConversion(rates, new FixedClock(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero))));

        var result = await service.TryAnswerAsync("SUM(Price) in VND as of 2026-12-29", new(null, null, null, null));

        Assert.NotNull(result);
        Assert.Contains("SUM(Price) = 95750 · 100-3190 · VND/item · VAT exclusive", result.Text);
        Assert.Contains("SUM(Price) = 752500 · 202152 · VND/item · VAT exclusive", result.Text);
        Assert.DoesNotContain("TABLE OF CONTENTS", result.Text);
    }

    [Fact]
    public async Task Quotes_MoreThanHundredRows_AggregatesDeterministicallyWithCappedRowTrace()
    {
        var rates = new FixedRateStore(new ExchangeRate
        {
            BaseCurrency = "USD", QuoteCurrency = "VND", Rate = 25000m,
            EffectiveDate = new DateOnly(2026, 12, 29), Source = "test bulletin",
            CreatedAtUtc = DateTimeOffset.UnixEpoch
        });
        var rows = Enumerable.Range(1, 105)
            .Select(_ => new[] { "001", "1", "USD", "item", "exclusive", "1" })
            .ToArray();
        var quote = BuildSheet("catalog.xlsx", "Quote",
            ["SKU", "Price", "Currency", "Unit", "VAT Basis", "Scale"], rows);

        var service = new StructuredTableQueryService(
            new FakeStructuredTableStore(new(true, false, [quote])),
            currencyConversion: new QuoteCurrencyConversion(rates, new FixedClock(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero))));

        var result = await service.TryAnswerAsync("SUM(Price) in VND as of 2026-12-29", new(null, null, null, null));

        Assert.NotNull(result);
        Assert.Contains("SUM(Price) = 2625000 · 001 · VND/item · VAT exclusive", result.Text);
        Assert.Contains("5 additional quote row(s)", result.Text);
    }

    [Fact]
    public async Task RegularExcelTable_WithNonQuoteQuery_ReturnsNullSoRagHandlesIt()
    {
        var sheet = BuildSheet("sales.xlsx", "Sales",
            ["Segment", "Country", "Sales", "Profit"],
            [["Government", "Canada", "100", "20"]]);
        var service = new StructuredTableQueryService(
            new FakeStructuredTableStore(new(true, false, [sheet])));

        var result = await service.TryAnswerAsync("Explain the business strategy in the sales report", new(null, null, null, null));

        Assert.Null(result);
    }

    private static TableSheetEvidence BuildSheet(string file, string sheetName, string[] headers, string[][] dataRows)
    {
        var doc = new KnowledgeDocument
        {
            Id = Guid.NewGuid(), FileName = file, ContentType = "test", ContentHash = file
        };
        var node = Guid.NewGuid();
        var meta = new DocumentSourceMeta(Sheet: sheetName, RowStart: 2, RowEnd: dataRows.Length + 1);
        var chunk = new DocumentChunk
        {
            DocumentId = doc.Id, NodeId = node, Content = sheetName, SourceMetaJson = DocumentSourceMeta.Serialize(meta)
        };
        doc.Chunks.Add(chunk);
        var parsedRows = dataRows.Select((cells, i) => new ParsedTableRow(i + 2, cells))
            .Prepend(new ParsedTableRow(1, headers)).ToArray();
        var sheet = Assert.Single(SpreadsheetProfiles.Create(doc, [new ParsedSheet(sheetName, parsedRows)]));
        return new TableSheetEvidence(sheet, doc.FileName, sheet.Rows,
            [new(chunk.Id, doc.Id, doc.FileName, 0, sheetName, sheetName, null, 0, 0, 0, NodeId: node, SourceMeta: meta)]);
    }

    private sealed class FixedRateStore(ExchangeRate rate) : IExchangeRateStore
    {
        public Task<ExchangeRate?> FindDirectAsync(string from, string to, DateOnly asOf, CancellationToken ct = default)
            => Task.FromResult<ExchangeRate?>(from == rate.BaseCurrency && to == rate.QuoteCurrency && rate.EffectiveDate <= asOf ? rate : null);

        public Task<ExchangeRate?> PublishGlobalAsync(ExchangeRate candidate, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static FakeStructuredTableStore CreateSalesTableStore(out RetrievalScope scope)
    {
        var tenantId = Guid.NewGuid();
        var notebookId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();

        var doc = new KnowledgeDocument
        {
            Id = docId,
            TenantId = tenantId,
            NotebookId = notebookId,
            FileName = "08_financial-sample.xlsx",
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ContentHash = "hash-sales",
            Status = DocumentStatus.Indexed,
        };

        var meta = new DocumentSourceMeta(Sheet: "Sheet1", RowStart: 2, RowEnd: 4);
        var chunk = new DocumentChunk
        {
            DocumentId = docId,
            NodeId = nodeId,
            Content = "Sales table rows",
            SourceMetaJson = DocumentSourceMeta.Serialize(meta),
        };
        doc.Chunks.Add(chunk);

        var sheet = new ParsedSheet("Sheet1",
        [
            new ParsedTableRow(1, ["Segment", "Country", "Sales", "Profit"]),
            new ParsedTableRow(2, ["Government", "Canada", "100", "20"]),
            new ParsedTableRow(3, ["Government", "Canada", "250", "50"]),
            new ParsedTableRow(4, ["Enterprise", "Germany", "150", "30"]),
        ]);

        var profile = Assert.Single(SpreadsheetProfiles.Create(doc, [sheet]));
        var evidence = new List<RetrievalResult>
        {
            new(chunk.Id, docId, doc.FileName, 0, chunk.Content, "Sheet: Sheet1", null, 1, 0, 0,
                NodeId: nodeId, SourceMeta: meta),
        };

        scope = new RetrievalScope(notebookId, docId, [docId], null);
        return new FakeStructuredTableStore(new TableSelection(
            HasSpreadsheets: true,
            ExceedsBudget: false,
            Sheets: [new TableSheetEvidence(profile, doc.FileName, profile.Rows, evidence)]));
    }

    [Fact]
    public async Task Sum_CleansExcelIeeeFloatNoise_WhilePreservingExactDecimals()
    {
        var notebookId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var doc = new KnowledgeDocument
        {
            Id = docId,
            TenantId = Guid.NewGuid(),
            NotebookId = notebookId,
            FileName = "FinancialSample.xlsx",
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ContentHash = "hash-float-noise",
            Status = DocumentStatus.Indexed
        };
        var meta = new DocumentSourceMeta(Sheet: "Sheet1", RowStart: 2, RowEnd: 4);
        var chunk = new DocumentChunk
        {
            DocumentId = docId,
            NodeId = nodeId,
            Content = "Sheet1 rows",
            SourceMetaJson = DocumentSourceMeta.Serialize(meta)
        };
        doc.Chunks.Add(chunk);

        var sheet = new ParsedSheet("Sheet1",
        [
            new ParsedTableRow(1, ["Segment", "Profit"]),
            new ParsedTableRow(2, ["Government", "11388173.16999999996603"]),
            new ParsedTableRow(3, ["Enterprise", "-614545.625"]),
        ]);
        var profile = Assert.Single(SpreadsheetProfiles.Create(doc, [sheet]));
        var evidence = new List<RetrievalResult>
        {
            new(chunk.Id, docId, doc.FileName, 0, chunk.Content, "Sheet: Sheet1", null, 1, 0, 0,
                NodeId: nodeId, SourceMeta: meta),
        };
        var tables = new FakeStructuredTableStore(new TableSelection(
            HasSpreadsheets: true,
            ExceedsBudget: false,
            Sheets: [new TableSheetEvidence(profile, doc.FileName, profile.Rows, evidence)]));
        var service = new StructuredTableQueryService(tables);

        var result = await service.TryAnswerAsync("SUM(Profit) FROM Sheet1 GROUP BY Segment", new RetrievalScope(notebookId, docId, [docId], null));

        Assert.NotNull(result);
        Assert.Contains("Government: SUM(Profit) = 11388173.17", result.Text);
        Assert.DoesNotContain("16999999996603", result.Text);
        Assert.Contains("Enterprise: SUM(Profit) = -614545.625", result.Text);
    }

    private sealed class FakeStructuredTableStore(TableSelection selection) : IStructuredTableStore
    {
        public Task<SheetPreview?> ReadSheetPreviewAsync(Guid documentId, string? sheet, int firstRow, int rowLimit,
            CancellationToken ct = default)
            => Task.FromResult<SheetPreview?>(null);

        public Task<TableSelection> ReadTablesAsync(RetrievalScope scope, int rowBudget, CancellationToken ct = default)
            => Task.FromResult(selection);
    }

    private sealed class StubTranslator(TableQueryPlan? plan) : ITableQueryTranslator
    {
        public int CallCount { get; private set; }

        public Task<TableQueryPlan?> TranslateAsync(
            string query,
            IReadOnlyList<TableSheetEvidence> sheets,
            CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(plan);
        }
    }
}
