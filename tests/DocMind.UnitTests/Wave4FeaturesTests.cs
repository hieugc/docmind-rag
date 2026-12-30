using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.UnitTests;

public sealed class Wave4FeaturesTests
{
    [Fact]
    public void CjkBigrams_Extracts2CharAndCompoundBigramsWithoutNoise()
    {
        Assert.Equal(["契約"], AccentInsensitiveText.CjkBigrams("契約"));
        Assert.Equal(["契約", "約価", "価格", "格条", "条件"], AccentInsensitiveText.CjkBigrams("契約価格条件"));
        Assert.Empty(AccentInsensitiveText.CjkBigrams("hello world 123"));
    }

    [Theory]
    [InlineData("Xin chào", true)]
    [InlineData("Xin chào!", true)]
    [InlineData("Hello", true)]
    [InlineData("Cảm ơn bạn", true)]
    [InlineData("Xin chào, giá mã 70120 là bao nhiêu?", false)]
    [InlineData("Hello?", false)]
    [InlineData("Tóm tắt tài liệu", false)]
    public void StandaloneGreeting_MatchesOnlyStrictAllowlist(string query, bool expected)
    {
        Assert.Equal(expected, RagChatService.IsStandaloneGreeting(query));
    }

    [Fact]
    public async Task AgentPlanner_AllowsSixQueries_AndRetriesOnceOnMalformedJson()
    {
        var prompts = new PromptSession(
            new StaticPromptSource("agent.planner", "Plan evidence collection as JSON."),
            NullLogger<PromptSession>.Instance, "OpenAI", "gpt-test");

        using var chat = new SequencedChatClient(
            "not valid json at all",
            """{"steps":[{"tool":"search_documents","queries":["SKU-1","SKU-2","SKU-3","SKU-4","SKU-5","SKU-6"]}]}""");
        var planner = new AgentPlanner(chat, prompts);

        var steps = await planner.PlanAsync("Compare 6 SKUs", CancellationToken.None);

        Assert.Equal(2, chat.Calls);
        var step = Assert.Single(steps);
        Assert.Equal(6, step.Queries?.Length);
    }

    [Fact]
    public async Task StructuredTableQuery_ExecutesAgentStructuredFxPlanWithoutTrailingRegexDsl()
    {
        var doc = new KnowledgeDocument { Id = Guid.NewGuid(), FileName = "quotes.xlsx", ContentType = "test", ContentHash = "h" };
        var nodeId = Guid.NewGuid();
        var sheetId = Guid.NewGuid();
        var sheet = new SpreadsheetSheet
        {
            Id = sheetId, TenantId = doc.TenantId, NotebookId = doc.NotebookId, DocumentId = doc.Id,
            Name = "Quotes", HeaderRow = 1,
            ColumnsJson = """[{"id":"c1","name":"SKU","type":3},{"id":"c2","name":"Price","type":1},{"id":"c3","name":"Currency","type":3},{"id":"c4","name":"Unit","type":3},{"id":"c5","name":"VAT Basis","type":3},{"id":"c6","name":"Scale","type":1}]""",
            Rows =
            [
                new SpreadsheetRow
                {
                    TenantId = doc.TenantId, SheetId = sheetId, RowNumber = 2, NodeId = nodeId,
                    CellsJson = """[{"text":"SKU-1","number":null,"boolean":null},{"text":"10","number":10,"boolean":null},{"text":"USD","number":null,"boolean":null},{"text":"item","number":null,"boolean":null},{"text":"exclusive","number":null,"boolean":null},{"text":"1","number":1,"boolean":null}]"""
                }
            ]
        };
        var evidence = new RetrievalResult(
            Guid.NewGuid(), doc.Id, doc.FileName, 0, "Quotes", "Quotes", 1, 0, 0, 1,
            NodeId: nodeId, SourceMeta: new DocumentSourceMeta(Sheet: "Quotes", RowStart: 2, RowEnd: 2));
        var store = new StaticTableStore([new TableSheetEvidence(sheet, doc.FileName, sheet.Rows, [evidence])]);
        var translator = new StaticTranslator(new TableQueryPlan("sum", "Price", "Quotes", null, null, TargetCurrency: "VND", AsOfDate: "2026-12-29"));
        var rates = new StaticRateStore(new ExchangeRate
        {
            BaseCurrency = "USD", QuoteCurrency = "VND", Rate = 25000m,
            EffectiveDate = new DateOnly(2026, 12, 29), Source = "VCB",
            CreatedAtUtc = DateTimeOffset.UnixEpoch
        });
        var service = new StructuredTableQueryService(
            store, translator, new QuoteCurrencyConversion(rates, TimeProvider.System));

        // Natural phrasing where currency is NOT trailing at end of query -> bypasses regex DSL and runs via structured plan!
        var answer = await service.TryAnswerAsync("Quy đổi tiền Việt cho tổng đơn giá báo giá ngày hôm nay giúp tôi", new RetrievalScope(null, null, null, null));

        Assert.NotNull(answer);
        Assert.Contains("250000", answer!.Text);
        Assert.Contains("VND", answer.Text);
    }

    private sealed class StaticPromptSource(string task, string body) : IPromptSource
    {
        public Task<System.Collections.Frozen.FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct)
        {
            var tpl = new PromptTemplate(body);
            var dict = new Dictionary<string, PromptVersion>
            {
                [task] = new PromptVersion(task, 1, tpl.ValidateAndHash(task), 1, tpl)
            };
            return Task.FromResult(System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(dict));
        }
    }

    private sealed class SequencedChatClient(params string[] responses) : IChatClient
    {
        public int Calls { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var idx = Math.Min(Calls, responses.Length - 1);
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responses[idx])));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class StaticTableStore(IReadOnlyList<TableSheetEvidence> sheets) : IStructuredTableStore
    {
        public Task<SheetPreview?> ReadSheetPreviewAsync(Guid documentId, string? sheet, int firstRow, int rowLimit, CancellationToken ct = default)
            => Task.FromResult<SheetPreview?>(null);
        public Task<TableSelection> ReadTablesAsync(RetrievalScope scope, int rowBudget, CancellationToken ct = default)
            => Task.FromResult(new TableSelection(true, false, sheets));
    }

    private sealed class StaticTranslator(TableQueryPlan plan) : ITableQueryTranslator
    {
        public Task<TableQueryPlan?> TranslateAsync(string query, IReadOnlyList<TableSheetEvidence> sheets, CancellationToken ct = default)
            => Task.FromResult<TableQueryPlan?>(plan);
    }

    private sealed class StaticRateStore(ExchangeRate rate) : IExchangeRateStore
    {
        public Task<ExchangeRate?> FindDirectAsync(string baseCurrency, string quoteCurrency, DateOnly asOf, CancellationToken ct = default)
            => Task.FromResult<ExchangeRate?>(baseCurrency == rate.BaseCurrency && quoteCurrency == rate.QuoteCurrency ? rate : null);
        public Task<ExchangeRate?> PublishGlobalAsync(ExchangeRate candidate, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
