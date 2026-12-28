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
