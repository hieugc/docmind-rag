using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class LiveV2Batch2Tests
{
    private sealed class StubTableStore(TableSelection selection) : IStructuredTableStore
    {
        public Task<SheetPreview?> ReadSheetPreviewAsync(Guid documentId, string? sheet, int firstRow, int rowLimit, CancellationToken ct = default)
            => Task.FromResult<SheetPreview?>(null);

        public Task<TableSelection> ReadTablesAsync(RetrievalScope scope, int rowBudget, CancellationToken ct = default)
            => Task.FromResult(selection);
    }

    private sealed class FixedRateStore(params ExchangeRate[] rates) : IExchangeRateStore
    {
        public Task<ExchangeRate?> FindDirectAsync(string from, string to, DateOnly asOf, CancellationToken ct = default)
            => Task.FromResult(rates.FirstOrDefault(r =>
                r.BaseCurrency.Equals(from, StringComparison.OrdinalIgnoreCase)
                && r.QuoteCurrency.Equals(to, StringComparison.OrdinalIgnoreCase)
                && r.EffectiveDate <= asOf));

        public Task<ExchangeRate?> PublishGlobalAsync(ExchangeRate rate, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class ScriptedDetailedTranslator(TableTranslationOutcome outcome) : ITableQueryTranslator
    {
        public int Calls { get; private set; }

        public Task<TableQueryPlan?> TranslateAsync(string query, IReadOnlyList<TableSheetEvidence> sheets, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(outcome.Plan);
        }

        public Task<TableTranslationOutcome> TranslateDetailedAsync(string query, IReadOnlyList<TableSheetEvidence> sheets, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(outcome);
        }
    }

    private static TableSheetEvidence BuildSheet(string fileName, string sheetName, string[] headers, params string[][] dataRows)
    {
        var docId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var parsedRows = new List<ParsedTableRow> { new(1, headers) };
        for (var i = 0; i < dataRows.Length; i++)
            parsedRows.Add(new ParsedTableRow(i + 2, dataRows[i]));

        var doc = new KnowledgeDocument
        {
            Id = docId,
            TenantId = Guid.NewGuid(),
            NotebookId = Guid.NewGuid(),
            FileName = fileName,
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ContentHash = "h-" + sheetName
        };
        var chunk = new DocumentChunk
        {
            DocumentId = docId,
            NodeId = nodeId,
            ChunkIndex = 0,
            Content = "sheet",
            SourceMetaJson = DocumentSourceMeta.Serialize(new DocumentSourceMeta(Sheet: sheetName, RowStart: 1, RowEnd: parsedRows.Count))
        };
        doc.Chunks.Add(chunk);
        var sheet = SpreadsheetProfiles.Create(doc, [new ParsedSheet(sheetName, parsedRows)]).Single();
        var evidence = new RetrievalResult(Guid.NewGuid(), docId, fileName, 0, "sheet", sheetName, null, 0, 0, 1,
            NodeId: nodeId, SourceMeta: new DocumentSourceMeta(Sheet: sheetName, RowStart: 1, RowEnd: parsedRows.Count));
        return new TableSheetEvidence(sheet, fileName, sheet.Rows, [evidence]);
    }

    [Fact]
    public async Task NaturalFxQuery_SkipsTryMatchNaturalLanguage_AndUsesTablePlanTargetCurrency()
    {
        var sheet = BuildSheet(
            "bang_luong.xlsx", "BaoGia_ThietBi",
            ["SKU", "ItemName", "Price", "Currency", "Unit", "VAT Basis", "Scale"],
            ["PUMP-8840", "Booster Pump", "420.50", "USD", "unit", "exclusive", "1"],
            ["CTRL-5510", "PLC Module", "285.00", "USD", "unit", "exclusive", "1"],
            ["FLOW-2100", "Flow Meter", "194.50", "USD", "unit", "exclusive", "1"]);

        var fx = new QuoteCurrencyConversion(
            new FixedRateStore(new ExchangeRate
            {
                BaseCurrency = "USD",
                QuoteCurrency = "VND",
                Rate = 25400m,
                EffectiveDate = new DateOnly(2026, 12, 30),
                Source = "live-v2",
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UnixEpoch
            }),
            TimeProvider.System);

        var translator = new ScriptedDetailedTranslator(new TableTranslationOutcome(
            TableTranslationStatus.Planned,
            new TableQueryPlan("SUM", "Price", "BaoGia_ThietBi", TargetCurrency: "VND", AsOfDate: "2026-12-30")));

        var service = new StructuredTableQueryService(
            new StubTableStore(new TableSelection(true, false, [sheet])),
            translator,
            fx);

        // Contains both "tổng" and "Price" so TryMatchNaturalLanguage would hijack it without FX if not guarded!
        var result = await service.TryAnswerAsync(
            "Tính tổng Price quy đổi sang tiền Việt theo tỷ giá ngày 2026-12-30 giúp mình",
            new RetrievalScope(null, null, null, null));

        Assert.Equal(1, translator.Calls);
        Assert.NotNull(result);
        Assert.Contains("10680700", result!.Text, StringComparison.Ordinal); // 420.50 * 25400
        Assert.Contains("7239000", result.Text, StringComparison.Ordinal);   // 285.00 * 25400
        Assert.Contains("4940300", result.Text, StringComparison.Ordinal);   // 194.50 * 25400
        Assert.Contains("VND", result.Text, StringComparison.Ordinal);
        Assert.Contains("25400", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SumAggregate_ReportsNonEmptyNumericCellsCount_WithoutConflatingBlankRows()
    {
        var sheet = BuildSheet(
            "payroll.xlsx", "NhanSu_Luong",
            ["MaNV", "PhongBan", "ThucNhan_VND"],
            ["NV-101", "Kỹ thuật", "100"],
            ["NV-102", "Kỹ thuật", "200"],
            ["NV-103", "Kỹ thuật", ""]);

        var service = new StructuredTableQueryService(new StubTableStore(new TableSelection(true, false, [sheet])));
        var result = await service.TryAnswerAsync("SUM(ThucNhan_VND) GROUP BY PhongBan", new RetrievalScope(null, null, null, null));

        Assert.NotNull(result);
        Assert.Contains("Kỹ thuật: SUM(ThucNhan_VND) = 300\n  (non-empty numeric cells: 2)", result!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TablePlanTimeout_ReturnsUnavailableOnAnalyticalQuery_AndNullOnPlainTextQuery()
    {
        var sheet = BuildSheet(
            "payroll.xlsx", "NhanSu_Luong",
            ["MaNV", "PhongBan", "ThucNhan_VND"],
            ["NV-101", "Kỹ thuật", "100"]);

        var timeoutTranslator = new ScriptedDetailedTranslator(
            new TableTranslationOutcome(TableTranslationStatus.TimedOut, Reason: "Timed out"));

        var service = new StructuredTableQueryService(
            new StubTableStore(new TableSelection(true, false, [sheet])),
            timeoutTranslator);

        var analytical = await service.TryAnswerAsync("Thống kê tổng lương theo phòng ban giúp mình", new RetrievalScope(null, null, null, null));
        Assert.NotNull(analytical);
        Assert.Empty(analytical!.Evidence);
        Assert.Contains("could not", analytical.Text, StringComparison.OrdinalIgnoreCase);

        var plainText = await service.TryAnswerAsync("Chính sách nghỉ phép năm của công ty là gì?", new RetrievalScope(null, null, null, null));
        Assert.Null(plainText);
    }

    [Fact]
    public async Task NaturalFxQuery_WithMultiSheetWorkbookFileName_MatchesQuoteSheetAndExcludesMissingEurRate()
    {
        var quoteSheet = BuildSheet(
            "bang_luong_nhan_su_q4_2026.xlsx", "BaoGia_ThietBi",
            ["SKU", "ItemName", "Price", "Currency", "Unit", "VAT Basis", "Scale"],
            ["PUMP-8840", "Booster Pump", "420.5", "USD", "unit", "exclusive", "1"],
            ["CTRL-5510", "PLC Module", "285.0", "USD", "unit", "exclusive", "1"],
            ["FLOW-2100", "Flow Meter", "194.5", "USD", "unit", "exclusive", "1"],
            ["SEAL-EU09", "Ceramic Seal Kit", "140.0", "EUR", "set", "exclusive", "1"]);
        var payrollSheet = BuildSheet(
            "bang_luong_nhan_su_q4_2026.xlsx", "NhanSu_Luong",
            ["MaNV", "PhongBan", "ThucNhan_VND"],
            ["NV-101", "Kỹ thuật", "28000000"]);
        var catalogSheet = BuildSheet(
            "catalog_thiet_bi_van_hanh_2026.pdf", "Page 1 — Figure 1",
            ["SKU Code", "Equipment Description", "Size/Spec", "Unit", "List Price (USD)"],
            ["PUMP-8840", "Booster Pump", "3HP", "unit", "420.50"]);

        var fx = new QuoteCurrencyConversion(
            new FixedRateStore(new ExchangeRate
            {
                BaseCurrency = "USD",
                QuoteCurrency = "VND",
                Rate = 25400m,
                EffectiveDate = new DateOnly(2026, 12, 30),
                Source = "live-v2-manual",
                IsActive = true,
                CreatedAtUtc = DateTimeOffset.UnixEpoch
            }),
            TimeProvider.System);

        // Model returns workbook filename instead of individual sheet name.
        var translator = new ScriptedDetailedTranslator(new TableTranslationOutcome(
            TableTranslationStatus.Planned,
            new TableQueryPlan("sum", "Price", "bang_luong_nhan_su_q4_2026.xlsx", TargetCurrency: "VND", AsOfDate: "2026-12-30")));

        var service = new StructuredTableQueryService(
            new StubTableStore(new TableSelection(true, false, [payrollSheet, quoteSheet, catalogSheet])),
            translator,
            fx);

        var result = await service.TryAnswerAsync(
            "Tính tổng đơn giá thiết bị quy đổi sang tiền Việt theo tỷ giá ngày 2026-12-30 giúp mình",
            new RetrievalScope(null, null, null, null));

        Assert.NotNull(result);
        Assert.Contains("10680700", result!.Text, StringComparison.Ordinal);
        Assert.Contains("7239000", result.Text, StringComparison.Ordinal);
        Assert.Contains("4940300", result.Text, StringComparison.Ordinal);
        Assert.Contains("missing_rate (EUR/VND)", result.Text, StringComparison.Ordinal);
        Assert.Contains("Incomplete coverage: 1 row(s) excluded", result.Text, StringComparison.Ordinal);
    }
}
