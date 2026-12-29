using System.Net;
using System.Net.Http.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace DocMind.IntegrationTests;

public sealed class QuoteCompatibilityTests
{
    private static readonly string[] Columns = ["SKU", "Price", "Currency", "Unit", "VAT Basis", "Scale"];

    [Fact]
    public async Task Quotes_TwoParsedWorkbooksAndOcrTable_PreserveExcludedRowsAndRowLevelVat()
    {
        using var a = Workbook(["001", "10", "USD", "item", "exclusive", "1"],
            ["001", "", "USD", "item", "exclusive", "1"]);
        using var b = Workbook(["001", "250", "VND", "box", "inclusive", "1000"]);
        var parser = new SpreadsheetDocumentParser();
        var first = await parser.ParseSpreadsheetAsync(a, "a.xlsx");
        var second = await parser.ParseSpreadsheetAsync(b, "b.xlsx");
        var html = "<table><tr>" + string.Concat(Columns.Select(c => $"<th>{c}</th>")) + "</tr>"
            + "<tr><td>001</td><td>3</td><td>USD</td><td>item</td><td>exclusive</td><td>1</td></tr>"
            + "<tr><td>001</td><td>4</td><td>USD</td><td>item</td><td>inclusive</td><td>1</td></tr>"
            + "<tr><td>001</td><td>5</td><td>$</td><td>item</td><td>exclusive</td><td>1</td></tr></table>";
        var ocr = OcrTableSheetExtractor.ExtractAndBind([new ParsedSegment(html, 5, "Quote", IsOcr: true,
            SourceMeta: new DocumentSourceMeta(Page: 5, Bbox: [10, 20, 30, 40], RegionType: "table"))]);

        var tables = new Tables([
            .. Evidence("a.xlsx", first.Segments, first.Sheets),
            .. Evidence("b.xlsx", second.Segments, second.Sheets),
            .. Evidence("c.pdf", ocr.Segments, ocr.Sheets)]);
        var service = new StructuredTableQueryService(tables);
        var result = await service.TryAnswerAsync("SUM(Price)", new(null, null, null, null));

        Assert.NotNull(result);
        Assert.Contains("original missing USD", result.Text);
        Assert.Contains("original 5 $", result.Text);
        Assert.Contains("Incomplete coverage: 2 row(s) excluded", result.Text);
        var totals = result.Text.Split("Combined by matching", StringSplitOptions.None)[1];
        Assert.Contains("SUM(Price) = 13 · 001 · USD/item · VAT exclusive", totals);
        Assert.Contains("SUM(Price) = 4 · 001 · USD/item · VAT inclusive", totals);
        Assert.Contains("SUM(Price) = 250000 · 001 · VND/box · VAT inclusive", totals);
        Assert.Equal(3, result.Evidence.Select(hit => hit.DocumentId).Distinct().Count());
        var pdf = Assert.Single(result.Evidence, hit => hit.FileName == "c.pdf");
        Assert.Equal(5, pdf.SourceMeta!.Page);
        Assert.Equal(new double[] { 10, 20, 30, 40 }, pdf.SourceMeta.Bbox);
        Assert.Equal(4, pdf.SourceMeta.RowEnd);
    }

    [Fact]
    public async Task OcrQuote_CaptionScaleAndFooterVatExceptionStayInTheirScope()
    {
        var html = """
            <table><caption>Currency: VND; Unit: item; VAT Basis: exclusive; Đơn vị: nghìn đồng</caption>
            <tr><th>SKU</th><th>Price</th></tr>
            <tr><td>001</td><td>10</td></tr>
            <tr><td>001</td><td>20*</td></tr>
            <tr><td>001</td><td>30**</td></tr>
            <tfoot><tr><td colspan="2">* VAT Basis: inclusive</td></tr></tfoot></table>
            """;
        var ocr = OcrTableSheetExtractor.ExtractAndBind([new ParsedSegment(html, 5, "Quote", IsOcr: true,
            SourceMeta: new DocumentSourceMeta(Page: 5, Bbox: [10, 20, 30, 40], RegionType: "table"))]);
        Assert.Single(ocr.Sheets);
        Assert.Contains("20*", Assert.Single(ocr.Segments).Text);
        var service = new StructuredTableQueryService(new Tables(Evidence("note.pdf", ocr.Segments, ocr.Sheets).ToArray()));
        var result = await service.TryAnswerAsync("SUM(Price)", new(null, null, null, null));
        Assert.NotNull(result);
        Assert.Contains("SUM(Price) = 10000 · 001 · VND/item · VAT exclusive", result.Text);
        Assert.Contains("SUM(Price) = 20000 · 001 · VND/item · VAT inclusive", result.Text);
        Assert.DoesNotContain("SUM(Price) = 30000", result.Text);
        Assert.Contains("Incomplete coverage: 1 row(s) excluded", result.Text);
        Assert.Equal(new double[] { 10, 20, 30, 40 }, Assert.Single(result.Evidence).SourceMeta!.Bbox);
    }

    [Fact]
    public async Task Quotes_ExplicitTargetWithoutRates_DoesNotSilentlyAnswerInOriginalCurrencies()
    {
        using var workbook = Workbook(["001", "10", "USD", "item", "exclusive", "1"],
            ["001", "10000", "VND", "item", "exclusive", "1"]);
        var parsed = await new SpreadsheetDocumentParser().ParseSpreadsheetAsync(workbook, "quote.xlsx");
        var service = new StructuredTableQueryService(new Tables(Evidence("quote.xlsx", parsed.Segments, parsed.Sheets).ToArray()));
        var result = await service.TryAnswerAsync("SUM(Price) in VND as of 2026-12-29", new(null, null, null, null));
        Assert.NotNull(result);
        Assert.Contains("missing_rate", result.Text);
        Assert.Contains("original 10 USD", result.Text);
        Assert.Contains("SUM(Price) = 10000 · 001 · VND/item", result.Text);
        Assert.DoesNotContain("SUM(Price) = 10 · 001 · USD", result.Text);
        var unsupported = await service.TryAnswerAsync("SUM(Price) in VND for SKU 001", new(null, null, null, null));
        Assert.NotNull(unsupported);
        Assert.Contains("invalid_fx_syntax", unsupported.Text);
        Assert.Contains("put the FX target last", unsupported.Text);
    }

    [Theory]
    [InlineData("2026-12-25", false)]
    [InlineData("2026-12-20", true)]
    public async Task Fx_AppliesOnlyOnExplicitRequestAndExcludesStaleRates(string date, bool stale)
    {
        var revision = new ExchangeRate { BaseCurrency = "USD", QuoteCurrency = "VND", Rate = 25000.40m,
            EffectiveDate = DateOnly.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            Source = "test bulletin", CreatedAtUtc = DateTimeOffset.UnixEpoch };
        var rates = new FixedRates(revision);
        using var workbook = Workbook(["001", "1", "USD", "item", "exclusive", "1"],
            ["001", "1", "USD", "item", "exclusive", "1"],
            ["001", "500", "VND", "item", "exclusive", "1"]);
        var parsed = await new SpreadsheetDocumentParser().ParseSpreadsheetAsync(workbook, "quote.xlsx");
        var service = new StructuredTableQueryService(
            new Tables(Evidence("quote.xlsx", parsed.Segments, parsed.Sheets).ToArray()),
            currencyConversion: new QuoteCurrencyConversion(rates, TimeProvider.System));
        var scope = new RetrievalScope(null, null, null, null);

        var original = await service.TryAnswerAsync("SUM(Price)", scope);
        Assert.NotNull(original);
        Assert.Equal(0, rates.Calls);
        Assert.Contains("SUM(Price) = 2 · 001 · USD/item", original.Text);
        var result = await service.TryAnswerAsync("SUM(Price) in VND as of 2026-12-29", scope);
        Assert.NotNull(result);
        Assert.Equal(1, rates.Calls);
        Assert.Contains("original 1 USD", result.Text);
        if (stale)
        {
            Assert.Contains("stale_rate", result.Text);
            Assert.Contains("Incomplete coverage: 2 row(s) excluded", result.Text);
            Assert.Contains("SUM(Price) = 500 · 001 · VND/item", result.Text);
        }
        else
        {
            Assert.Contains("SUM(Price) = 50501 · 001 · VND/item", result.Text);
            Assert.Contains($"effective {date}, source test bulletin, revision {revision.Id}", result.Text);
            Assert.Contains("Rounding difference versus sum of rounded lines: 1 VND", result.Text);
        }
    }

    [Theory]
    [InlineData("SUM", "SUM(Price) = 50001", true)]
    [InlineData("AVG", "AVG(Price) = 25000", false)]
    public async Task Fx_RoundsFinalAggregateAndReportsLineRoundingDifferenceOnlyForSum(
        string operation, string expected, bool reportDifference)
    {
        var rates = new FixedRates(new ExchangeRate
        {
            BaseCurrency = "USD", QuoteCurrency = "VND", Rate = 25000.40m,
            EffectiveDate = new DateOnly(2026, 12, 29), Source = "test bulletin",
            CreatedAtUtc = DateTimeOffset.UnixEpoch
        });
        using var workbook = Workbook(["001", "1", "USD", "item", "exclusive", "1"],
            ["001", "1", "USD", "item", "exclusive", "1"]);
        var parsed = await new SpreadsheetDocumentParser().ParseSpreadsheetAsync(workbook, "rounding.xlsx");
        var service = new StructuredTableQueryService(
            new Tables(Evidence("rounding.xlsx", parsed.Segments, parsed.Sheets).ToArray()),
            currencyConversion: new QuoteCurrencyConversion(rates, new FixedClock(
                new DateTimeOffset(2026, 12, 28, 18, 0, 0, TimeSpan.Zero))));

        var result = await service.TryAnswerAsync($"{operation}(Price) in VND", new(null, null, null, null));

        Assert.NotNull(result);
        Assert.Contains(expected, result.Text);
        Assert.Contains("Converted 25000.4 VND before rounding", result.Text);
        Assert.Equal(1, rates.Calls);
        const string note = "Rounding difference versus sum of rounded lines:";
        if (reportDifference)
            Assert.Contains($"{note} 1 VND.", result.Text);
        else
            Assert.DoesNotContain(note, result.Text);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task Fx_ColumnIdCannotConvertQuantityInOtherWorkbook()
    {
        using var workbook = Workbook(["001", "10", "VND", "item", "exclusive", "1"]);
        var first = await new SpreadsheetDocumentParser().ParseSpreadsheetAsync(workbook, "a.xlsx");
        using var other = Workbook(["001", "3", "USD", "item", "exclusive", "1"]);
        var second = await new SpreadsheetDocumentParser().ParseSpreadsheetAsync(other, "b.xlsx");
        var sheet = Assert.Single(second.Sheets);
        var headers = sheet.Rows[0].Cells.ToArray();
        headers[1] = "Quantity";
        var changed = sheet with { Rows = [new ParsedTableRow(1, headers), .. sheet.Rows.Skip(1)] };
        var rates = new FixedRates(new ExchangeRate { BaseCurrency = "USD", QuoteCurrency = "VND",
            Rate = 25000, EffectiveDate = new DateOnly(2026, 12, 29), Source = "test bulletin",
            CreatedAtUtc = DateTimeOffset.UnixEpoch });
        var service = new StructuredTableQueryService(new Tables([
            .. Evidence("a.xlsx", first.Segments, first.Sheets),
            .. Evidence("b.xlsx", second.Segments, [changed])]), currencyConversion: new QuoteCurrencyConversion(rates, TimeProvider.System));
        var result = await service.TryAnswerAsync("SUM(c2) in VND as of 2026-12-29", new(null, null, null, null));

        Assert.NotNull(result);
        Assert.Contains("non-price column", result.Text);
        Assert.Contains("SUM(c2) = 10 · 001 · VND/item", result.Text);
        Assert.Equal(0, rates.Calls);
    }

    [PostgresFact]
    public async Task Fx_PostgresRevisionIsAtomicAndSelectedAsOfDate()
    {
        using var database = TestPostgresDatabase.Create();
        var tenant = new MutableTenantContext();
        await using var first = Context();
        var store = new PostgresExchangeRateStore(first);
        var date = new DateOnly(2026, 12, 29);
        var original = await store.PublishGlobalAsync(Rate(25000, date));
        Assert.NotNull(original);
        Assert.Equal(original.Id, (await store.PublishGlobalAsync(Rate(25000, date)))?.Id);
        await using var second = Context();
        var other = new PostgresExchangeRateStore(second);
        var writes = await Task.WhenAll(store.PublishGlobalAsync(Rate(25100, date)), other.PublishGlobalAsync(Rate(25200, date)));
        Assert.Contains(writes, result => result is not null);
        await using var check = Context();
        var latest = new PostgresExchangeRateStore(check);
        Assert.Null(await latest.FindDirectAsync("USD", "VND", date.AddDays(-1)));
        Assert.Null(await latest.FindDirectAsync("VND", "USD", date));
        Assert.Contains((await latest.FindDirectAsync("USD", "VND", date))!.Rate, new[] { 25100m, 25200m });
        Assert.Equal(1, await check.ExchangeRates.CountAsync(rate => rate.IsActive));
        Assert.False((await check.ExchangeRates.SingleAsync(rate => rate.Id == original.Id)).IsActive);

        DocMindDbContext Context() => new(new DbContextOptionsBuilder<DocMindDbContext>()
            .UseNpgsql(database.ConnectionString, builder => builder.UseVector()).Options, tenant);

        static ExchangeRate Rate(decimal value, DateOnly day) => new()
        {
            BaseCurrency = "USD", QuoteCurrency = "VND", Rate = value, EffectiveDate = day,
            Source = "test bulletin", CreatedAtUtc = DateTimeOffset.UnixEpoch
        };
    }

    [PostgresFact]
    public async Task Fx_AdminEndpointRejectsAnonymousEvenInDemoAndAllowsExistingAdmin()
    {
        using var root = new WebApplicationFactory<Program>();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: false);
            builder.UseSetting("Auth:Mode", "DemoBypass");
            builder.UseSetting("Auth:AdminApiKey", "fx-test-admin-key");
        });
        using var client = factory.CreateClient();
        var payload = new { from = "USD", to = "VND", rate = 25000m, effectiveDate = "2026-12-29", source = "test bulletin" };
        using var denied = await client.PutAsJsonAsync("/api/admin/fx-rates", payload);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        client.DefaultRequestHeaders.Add("X-Admin-Key", "fx-test-admin-key");
        using var invalid = await client.PutAsJsonAsync("/api/admin/fx-rates",
            new { from = "USD", to = "VND", rate = 0m, effectiveDate = "2026-12-29", source = "test bulletin" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var written = await client.PutAsJsonAsync("/api/admin/fx-rates", payload);
        Assert.Equal(HttpStatusCode.OK, written.StatusCode);
    }

    [Fact]
    public async Task OcrCrossPageLinkedQuoteTable_PreservesPage2CitationBboxThroughTreeBuilder()
    {
        const string p1 = """
            <table>
              <tr><th>SKU</th><th>List Price</th><th>Currency</th><th>Unit</th><th>VAT Basis</th><th>Scale</th></tr>
              <tr><td>100-3189</td><td>2.79</td><td>USD</td><td>item</td><td>exclusive</td><td>1</td></tr>
            </table>
            """;
        const string p2 = """
            <table>
              <tr><th>SKU</th><th>List Price</th><th>Currency</th><th>Unit</th><th>VAT Basis</th><th>Scale</th></tr>
              <tr><td>100-3190</td><td>3.83</td><td>USD</td><td>item</td><td>exclusive</td><td>1</td></tr>
            </table>
            """;
        var linked = DocumentTextPostProcessor.LinkCrossPageTables([
            new ParsedSegment(p1, PageNumber: 1, SectionTitle: "Page 1 — table", IsOcr: true,
                SourceMeta: new DocumentSourceMeta(Page: 1, Bbox: [10, 20, 30, 40], RegionType: "table")),
            new ParsedSegment(p2, PageNumber: 2, SectionTitle: "Page 2 — table", IsOcr: true,
                SourceMeta: new DocumentSourceMeta(Page: 2, Bbox: [50, 60, 70, 80], RegionType: "table"))
        ]);
        var ocr = OcrTableSheetExtractor.ExtractAndBind(linked);
        var doc = new KnowledgeDocument
        {
            Id = Guid.NewGuid(), FileName = "tigre_100-3189.pdf", ContentType = "application/pdf", ContentHash = "tigre"
        };
        var builder = new DocumentTreeBuilder(doc);
        for (var i = 0; i < ocr.Segments.Count; i++)
        {
            var seg = ocr.Segments[i];
            var nodeId = builder.Add(seg, i);
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id, NodeId = nodeId, Content = seg.Text,
                PageNumber = seg.PageNumber, SectionTitle = seg.SectionTitle, IsOcr = seg.IsOcr,
                SourceMetaJson = DocumentSourceMeta.Serialize(seg.SourceMeta)
            });
        }
        doc.Nodes.AddRange(builder.Build());
        var evidence = doc.Chunks.Select(chunk => DocumentTreeContext.AsEvidence(doc, chunk)).ToArray();
        var sheets = SpreadsheetProfiles.Create(doc, ocr.Sheets)
            .Select(profile => new TableSheetEvidence(profile, doc.FileName, profile.Rows, evidence)).ToArray();

        var service = new StructuredTableQueryService(new Tables(sheets));
        var result = await service.TryAnswerAsync("SUM(Price) WHERE SKU = '100-3190'", new(null, null, null, null));

        Assert.NotNull(result);
        Assert.Contains("SUM(Price) = 3.83 · 100-3190 · USD/item · VAT exclusive", result.Text);
        var hit = Assert.Single(result.Evidence);
        Assert.Equal(2, hit.SourceMeta?.Page);
        Assert.Equal(new double[] { 50, 60, 70, 80 }, hit.SourceMeta?.Bbox);
    }

    [Fact]
    public async Task Quotes_ExplicitFxWithMissingSheetOrMissingPriceColumn_NeverReturnsNullToLlm()
    {
        using var a = Workbook(["001", "10", "USD", "item", "exclusive", "1"]);
        using var b = Workbook(["002", "20", "USD", "item", "exclusive", "1"]);
        var parser = new SpreadsheetDocumentParser();
        var first = await parser.ParseSpreadsheetAsync(a, "a.xlsx");
        var second = await parser.ParseSpreadsheetAsync(b, "b.xlsx");
        var rates = new FixedRates(new ExchangeRate
        {
            BaseCurrency = "USD", QuoteCurrency = "VND", Rate = 25000m,
            EffectiveDate = new DateOnly(2026, 12, 29), Source = "test bulletin",
            CreatedAtUtc = DateTimeOffset.UnixEpoch
        });
        var service = new StructuredTableQueryService(
            new Tables([.. Evidence("a.xlsx", first.Segments, first.Sheets), .. Evidence("b.xlsx", second.Segments, second.Sheets)]),
            currencyConversion: new QuoteCurrencyConversion(rates, TimeProvider.System));

        var missingSheet = await service.TryAnswerAsync("SUM(Price) FROM MissingSheet in VND as of 2026-12-29", new(null, null, null, null));
        var missingCol = await service.TryAnswerAsync("SUM(UnknownCol) in VND as of 2026-12-29", new(null, null, null, null));

        Assert.NotNull(missingSheet);
        Assert.NotNull(missingCol);
        Assert.Equal(0, rates.Calls);
    }

    private sealed class FixedRates(ExchangeRate rate) : IExchangeRateStore
    {
        public int Calls { get; private set; }
        public Task<ExchangeRate?> FindDirectAsync(string from, string to, DateOnly asOf, CancellationToken ct = default)
        {
            Calls++;
            Assert.Equal(new DateOnly(2026, 12, 29), asOf);
            return Task.FromResult<ExchangeRate?>(from == rate.BaseCurrency && to == rate.QuoteCurrency ? rate : null);
        }

        public Task<ExchangeRate?> PublishGlobalAsync(ExchangeRate candidate, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private static IEnumerable<TableSheetEvidence> Evidence(string file, IReadOnlyList<ParsedSegment> segments, IReadOnlyList<ParsedSheet> sheets)
    {
        var doc = new KnowledgeDocument { Id = Guid.NewGuid(), FileName = file, ContentHash = file, ContentType = "test" };
        foreach (var segment in segments.Where(s => s.SourceMeta?.Sheet is not null))
        {
            doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = Guid.NewGuid(), Content = segment.Text,
                PageNumber = segment.PageNumber, SourceMetaJson = DocumentSourceMeta.Serialize(segment.SourceMeta) });
        }

        var evidence = doc.Chunks.Select(chunk => DocumentTreeContext.AsEvidence(doc, chunk)).ToArray();
        return SpreadsheetProfiles.Create(doc, sheets).Select(profile => new TableSheetEvidence(profile, file, profile.Rows, evidence));
    }

    private static MemoryStream Workbook(params string[][] values)
    {
        var stream = new MemoryStream();
        using (var xl = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook, true))
        {
            var workbook = xl.AddWorkbookPart();
            workbook.Workbook = new Workbook();
            var part = workbook.AddNewPart<WorksheetPart>();
            part.Worksheet = new Worksheet(new SheetData(values.Prepend(Columns).Select((row, rowIndex) =>
                new Row(row.Select((value, col) => new Cell { CellReference = $"{(char)('A' + col)}{rowIndex + 1}",
                    DataType = CellValues.String, CellValue = new CellValue(value) })))));
            workbook.Workbook.AppendChild(new Sheets()).Append(new Sheet { Id = workbook.GetIdOfPart(part), SheetId = 1, Name = "Quote" });
            workbook.Workbook.Save();
        }
        stream.Position = 0;
        return stream;
    }

    private sealed class Tables(TableSheetEvidence[] sheets) : IStructuredTableStore
    {
        public Task<TableSelection> ReadTablesAsync(RetrievalScope scope, int rowBudget, CancellationToken ct = default)
            => Task.FromResult(new TableSelection(true, false, sheets));

        public Task<SheetPreview?> ReadSheetPreviewAsync(Guid documentId, string? sheet, int firstRow, int rowLimit, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
