using System.Runtime.CompilerServices;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class AdaptiveRetrievalTests
{
    private sealed class Planner(string plan, string rewrite) : DelegatingChatClient(new MockChatClient())
    {
        public int Calls;
        public int Tools;
        public string Evidence = "";
        public string PlannerInput = "";
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Calls == 1) PlannerInput = messages.Last().Text;
            if (plan == "native")
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("id1", "search_documents", new Dictionary<string, object?>
                    {
                        ["queries"] = new[] { "VAT" }, ["fileName"] = "b-2025-Q2.pdf"
                    })
                ])));
            }
            Tools = Math.Max(Tools, options?.Tools?.Count ?? 0);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                Calls == 1 ? plan : System.Text.Json.JsonSerializer.Serialize(new { query = rewrite }))));
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Evidence = messages.ElementAt(1).Text;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Result [1]");
        }
    }

    private sealed class Table(Guid id) : IStructuredTableQueryService
    {
        public Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default)
            => Task.FromResult<StructuredTableAnswer?>(new("SUM(Price) = 12.34 [1]",
                [new RetrievalResult(Guid.NewGuid(), id, "a.xlsx", 0, "rows 2–3", null, null, 0, 0, 1, ContextExcerpt: "Original table excerpt")]));
    }

    private static async Task<(IReadOnlyList<Citation> Hits, string Data, int Calls, int Tools, string PlannerInput)> Run(
        string plan, bool useTable = false, bool missing = false, int topK = 1, string rewrite = "unfindable", string query = "VAT")
    {
        using var client = new Planner(plan, rewrite);
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b.UseSetting("Rag:EnableAgentPlanner", "true")
            .UseSetting("Rag:FullContextMaxTokens", "0").ConfigureTestServices(s =>
            {
                s.AddKeyedSingleton<IChatClient>("bounded-retry", client);
                s.AddSingleton<IChatClient>(client);
            }));
        using var services = app.Services.CreateScope();
        var sp = services.ServiceProvider;
        var store = sp.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var ids = new List<Guid>();
        foreach (var file in new[] { "a.xlsx", "b-2025-Q2.pdf", "c.pdf", "outside.pdf" })
        {
            var doc = new KnowledgeDocument { FileName = file, ContentHash = file, ContentType = "test",
                TenantId = book.TenantId, NotebookId = book.Id, Status = DocumentStatus.Indexed };
            var rootNode = DocumentTreeBuilder.CreateRoot(doc) with
            {
                SummaryText = "Summary of " + file,
                SourceMetaJson = DocumentSourceMeta.Serialize(new DocumentSourceMeta(Category: "Finance", Tags: ["quote"]))
            };
            doc.Nodes.Add(rootNode);
            doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = rootNode.Id, PageNumber = 3,
                Content = missing && file == "c.pdf" ? "desert" : "VAT terms for " + file });
            await store.SaveAsync(doc);
            if (file != "outside.pdf") ids.Add(doc.Id);
        }
        var chat = useTable ? ActivatorUtilities.CreateInstance<RagChatService>(sp, new Table(ids[0]))
            : sp.GetRequiredService<RagChatService>();
        IReadOnlyList<Citation> hits = [];
        await foreach (var item in chat.StreamAnswerAsync(new ChatRequest(query, NotebookId: book.Id,
            DocumentIds: ids, TopK: topK), "Mock"))
            if (item.Citations is not null) hits = item.Citations;
        Assert.DoesNotContain("outside.pdf", client.Evidence);
        return (hits, client.Evidence, client.Calls, client.Tools, client.PlannerInput);
    }

    [PostgresFact]
    public async Task ListingQuotesInCurrencyKeepsDocumentPlanner()
    {
        var result = await Run("""{"steps":[{"tool":"search_documents","query":"VAT","fileName":"b-2025-Q2.pdf"}]}""",
            query: "List quotes in USD");
        Assert.Equal(1, result.Calls);
        Assert.Equal("b-2025-Q2.pdf", Assert.Single(result.Hits).FileName);
    }

    [PostgresFact]
    public async Task NativeCallUsesValidatedScopeAndEmptyFilterRecoversWithinSelection()
    {
        // Planner-inferred fileName applies as a soft boost (#1 rank) without hiding sibling docs in selection.
        var native = await Run("native", topK: 3);
        Assert.Equal("b-2025-Q2.pdf", native.Hits[0].FileName);
        Assert.DoesNotContain(native.Hits, h => h.FileName == "outside.pdf");
        // Explicit user mention of the fileName retains hard filtering.
        var explicitMention = await Run("native", topK: 3, query: "VAT in b-2025-Q2.pdf");
        Assert.Equal("b-2025-Q2.pdf", Assert.Single(explicitMention.Hits).FileName);
        var narrow = await Run("""{"steps":[{"tool":"search_documents","page":99}]}""", topK: 3);
        Assert.Equal(3, narrow.Hits.Count);
        Assert.DoesNotContain(narrow.Hits, h => h.FileName == "outside.pdf");
    }

    [PostgresFact]
    public async Task OneAnswerCombinesExactDataWithFilteredTerms()
    {
        var result = await Run("""{"steps":[{"tool":"query_tables","query":"SUM(Price)"},{"tool":"search_documents","query":"VAT","fileName":"b-2025-Q2.pdf"}]}""", true);
        Assert.Contains("<table_calculation>", result.Data);
        Assert.Contains("SUM(Price) = 12.34", result.Data);
        Assert.Contains("<context_excerpt>Original table excerpt</context_excerpt>", result.Data);
        Assert.Contains("VAT terms for b-2025-Q2.pdf", result.Data);
        Assert.Equal(3, result.Tools);
    }

    [PostgresFact]
    public async Task OverviewIncludesEveryScopedRootEvenWithoutSummaryEmbeddings()
    {
        var result = await Run("""{"steps":[{"tool":"get_document_overview"}]}""");
        Assert.Equal(3, result.Hits.Select(h => h.DocumentId).Distinct().Count());
        foreach (var file in new[] { "a.xlsx", "b-2025-Q2.pdf", "c.pdf" }) Assert.Contains("Summary of " + file, result.Data);
    }

    [PostgresFact]
    public async Task MetadataNarrowsParallelSearchBeforeRanking()
    {
        var result = await Run("""{"steps":[{"tool":"search_documents","queries":["VAT","terms"],"year":2025,"quarter":2,"page":3,"category":"Finance","tags":["quote"]}]}""", topK: 3);
        Assert.Equal("b-2025-Q2.pdf", Assert.Single(result.Hits).FileName);
        Assert.Equal(1, result.Calls);
    }

    [PostgresFact]
    public async Task MissingSourceGetsOnlyOneRewriteAndCoverageNotice()
    {
        var result = await Run("""{"requireCoverage":true,"steps":[{"tool":"search_documents","query":"VAT"}]}""", missing: true, topK: 3);
        Assert.Equal(2, result.Calls);
        Assert.Contains("<coverage_notice>", result.Data);
        Assert.Contains("c.pdf", result.Data);
        Assert.DoesNotContain(result.Hits, h => h.FileName == "c.pdf");
    }

    [PostgresFact]
    public async Task SingleSourceIntentDoesNotRepairOrEmitCoverageNotice()
    {
        var result = await Run("""{"requireCoverage":false,"steps":[{"tool":"search_documents","query":"VAT"}]}""", missing: true, topK: 3);
        Assert.Equal(1, result.Calls);
        Assert.DoesNotContain("<coverage_notice>", result.Data);
    }

    [PostgresFact]
    public async Task ZeroHitsForSingleSourceIntentMayRewriteOnce()
    {
        var result = await Run("""{"steps":[{"tool":"search_documents","query":"neverexists","fileName":"b-2025-Q2.pdf"}]}""");
        Assert.Equal(2, result.Calls);
        Assert.DoesNotContain("<coverage_notice>", result.Data);
    }

    [PostgresFact]
    public async Task PlannerReceivesScopedCatalogAndAbbreviatedFileNameResolves()
    {
        var result = await Run("""{"steps":[{"tool":"search_documents","query":"VAT","fileName":"B-2025-q2"}]}""", topK: 3);
        Assert.Equal("b-2025-Q2.pdf", result.Hits[0].FileName);
        Assert.Contains("b-2025-Q2.pdf", result.PlannerInput);
        Assert.Contains("Finance", result.PlannerInput);
        Assert.Contains("quote", result.PlannerInput);
        Assert.DoesNotContain("outside.pdf", result.PlannerInput);
    }

    [PostgresFact]
    public async Task AutomaticSearchDoesNotInsertUnmatchedOverviewDocuments()
    {
        var result = await Run("{}", missing: true, topK: 1);
        Assert.Single(result.Hits);
        Assert.DoesNotContain("c.pdf", result.Data);
    }

    [PostgresFact]
    public async Task CoverageRepairDiscardsTheLastPlannerFilterWithoutWideningSelection()
    {
        var result = await Run("""
            {"steps":[{"tool":"search_documents","query":"VAT","page":3},
                      {"tool":"search_documents","query":"VAT","fileName":"b-2025-Q2.pdf"}]}
            """, missing: true, topK: 3, rewrite: "desert");
        Assert.Equal(2, result.Calls);
        Assert.Equal(3, result.Hits.Select(h => h.DocumentId).Distinct().Count());
        Assert.Contains(result.Hits, h => h.FileName == "c.pdf");
        Assert.DoesNotContain("<coverage_notice>", result.Data);
    }

    private sealed class CutoffAllReranker : IReranker
    {
        public bool IsEnabled => true;
        public Task<RerankOutcome> RerankAsync(string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken ct = default)
            => Task.FromResult(new RerankOutcome([], 5, Reranked: true, FallbackUsed: false,
                CutoffApplied: true, TopScore: 0.001, FilteredCount: candidates.Count));
    }

    [PostgresFact]
    public async Task OverviewQuery_BypassesRerankMinScoreCutoff_AndReturnsAllNotebookDocs()
    {
        using var client = new Planner("""{"steps":[{"tool":"get_document_overview"}]}""", "overview");
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b.UseSetting("Rag:EnableAgentPlanner", "true")
            .UseSetting("Rag:FullContextMaxTokens", "0").ConfigureTestServices(s =>
            {
                s.AddKeyedSingleton<IChatClient>("bounded-retry", client);
                s.AddSingleton<IChatClient>(client);
                s.AddSingleton<IReranker>(new CutoffAllReranker());
            }));
        using var services = app.Services.CreateScope();
        var sp = services.ServiceProvider;
        var store = sp.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var ids = new List<Guid>();
        foreach (var file in new[] { "decree.pdf", "form1040.pdf", "sales.xlsx" })
        {
            var doc = new KnowledgeDocument { FileName = file, ContentHash = file, ContentType = "test",
                TenantId = book.TenantId, NotebookId = book.Id, Status = DocumentStatus.Indexed };
            var rootNode = DocumentTreeBuilder.CreateRoot(doc) with { SummaryText = "Summary of " + file };
            doc.Nodes.Add(rootNode);
            doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = rootNode.Id, Content = "Body of " + file });
            await store.SaveAsync(doc);
            ids.Add(doc.Id);
        }

        var chat = sp.GetRequiredService<RagChatService>();
        IReadOnlyList<Citation> hits = [];
        RetrievalMetrics? metrics = null;
        await foreach (var item in chat.StreamAnswerAsync(new ChatRequest(
            "Trong các file mình tải lên có những gì? Tóm tắt chủ đề từng file.",
            NotebookId: book.Id, DocumentIds: ids, TopK: 5), "OpenAI"))
        {
            if (item.Citations is not null) hits = item.Citations;
            if (item.Metrics is not null) metrics = item.Metrics;
        }

        Assert.False(metrics?.Abstained ?? true);
        Assert.Equal(3, hits.Select(h => h.DocumentId).Distinct().Count());
    }

    private sealed class CitedHighIndexChatClient : DelegatingChatClient
    {
        public CitedHighIndexChatClient() : base(new MockChatClient()) { }
        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Verified values appear in passages [30] and [32].");
        }
    }

    [PostgresFact]
    public async Task PersistedCitations_RetainsExplicitlyReferencedIndicesBeyond24()
    {
        using var client = new CitedHighIndexChatClient();
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b.UseSetting("Rag:EnableAgentPlanner", "false")
            .UseSetting("Rag:FullContextMaxTokens", "40000").ConfigureTestServices(s =>
            {
                s.AddKeyedSingleton<IChatClient>("bounded-retry", client);
                s.AddSingleton<IChatClient>(client);
            }));
        using var services = app.Services.CreateScope();
        var sp = services.ServiceProvider;
        var store = sp.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();

        var doc = new KnowledgeDocument
        {
            FileName = "large-spec.pdf", ContentHash = "large-spec", ContentType = "application/pdf",
            TenantId = book.TenantId, NotebookId = book.Id, Status = DocumentStatus.Indexed, ChunkCount = 34
        };
        var rootNode = DocumentTreeBuilder.CreateRoot(doc);
        doc.Nodes.Add(rootNode);
        for (var i = 0; i < 34; i++)
        {
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id, ChunkIndex = i, NodeId = rootNode.Id, PageNumber = i + 1,
                Content = $"Clause {i + 1}: specification value {100 + i}", TokenEstimate = 15
            });
        }
        await store.SaveAsync(doc);

        var chat = sp.GetRequiredService<RagChatService>();
        Guid? sessionId = null;
        await foreach (var item in chat.StreamAnswerAsync(new ChatRequest("Check clause 30 and 32", NotebookId: book.Id, DocumentIds: [doc.Id]), "OpenAI"))
            sessionId ??= item.SessionId;

        Assert.NotNull(sessionId);
        var saved = await store.ListChatMessagesAsync(sessionId.Value);
        var assistant = Assert.Single(saved, m => m.Role == "assistant");
        var citations = System.Text.Json.JsonSerializer.Deserialize<IReadOnlyList<Citation>>(
            assistant.CitationsJson!, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        Assert.Contains(citations, c => c.Index == 30);
        Assert.Contains(citations, c => c.Index == 32);
    }

    [PostgresFact]
    public async Task MultiSkuQuery_SplitsIdentifiersAndPreservesAllMatchedDocuments()
    {
        using var client = new Planner("""{"steps":[{"tool":"search_documents","queries":["Giá các mã 70120, 202152, 100-3190"]}]}""", "100-3190");
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b.UseSetting("Rag:EnableAgentPlanner", "true")
            .UseSetting("Rag:FullContextMaxTokens", "0").ConfigureTestServices(s =>
            {
                s.AddKeyedSingleton<IChatClient>("bounded-retry", client);
                s.AddSingleton<IChatClient>(client);
            }));
        using var services = app.Services.CreateScope();
        var sp = services.ServiceProvider;
        var store = sp.GetRequiredService<IDocumentStore>();
        var emb = sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
        var book = await store.EnsureDefaultNotebookAsync();

        async Task<Guid> SaveDocAsync(string file, params string[] contents)
        {
            var doc = new KnowledgeDocument
            {
                FileName = file, ContentHash = file, ContentType = "application/pdf",
                TenantId = book.TenantId, NotebookId = book.Id, Status = DocumentStatus.Indexed, ChunkCount = contents.Length
            };
            var rootNode = DocumentTreeBuilder.CreateRoot(doc);
            doc.Nodes.Add(rootNode);
            for (var i = 0; i < contents.Length; i++)
            {
                var vec = (await emb.GenerateVectorAsync(contents[i])).ToArray();
                doc.Chunks.Add(new DocumentChunk
                {
                    DocumentId = doc.Id, ChunkIndex = i, NodeId = rootNode.Id, PageNumber = i + 1,
                    Content = contents[i], Embedding = vec
                });
            }
            await store.SaveAsync(doc);
            return doc.Id;
        }

        var d1 = await SaveDocAsync("catalog-a.pdf",
            "SKU 70120 PVC elbow price 12.50 USD",
            "SKU 70120 fitting spec 12.50 USD",
            "SKU 70120 package 12.50 USD",
            "SKU 70120 warranty terms",
            "SKU 70120 shipping notes");
        var d2 = await SaveDocAsync("catalog-b.pdf",
            "SKU 202152 PVC tee price 18.00 USD",
            "SKU 202152 dimension 18.00 USD",
            "SKU 202152 packing list");
        var d3 = await SaveDocAsync("tigre_100-3189.pdf",
            "General catalog cover page",
            "Terms and conditions of sale",
            "Regional warehouse directory",
            "Delivery lead times",
            "SKU 100-3190 DWV0119 price 3.83 USD");

        var chat = sp.GetRequiredService<RagChatService>();
        IReadOnlyList<Citation> hits = [];
        await foreach (var item in chat.StreamAnswerAsync(new ChatRequest(
            "Cho mình giá của các mã 70120, 202152 và 100-3190?",
            NotebookId: book.Id, DocumentIds: [d1, d2, d3], TopK: 3), "OpenAI"))
        {
            if (item.Citations is not null) hits = item.Citations;
        }

        Assert.Contains(hits, h => h.FileName == "catalog-a.pdf" && h.Snippet.Contains("70120", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.FileName == "catalog-b.pdf" && h.Snippet.Contains("202152", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.FileName == "tigre_100-3189.pdf" && h.Snippet.Contains("100-3190", StringComparison.Ordinal));
    }

    private sealed class FxErrorTable : IStructuredTableQueryService
    {
        public Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default)
            => Task.FromResult<StructuredTableAnswer?>(new("invalid_fx_date: use YYYY-MM-DD.", []));
    }

    [PostgresFact]
    public async Task NonMockChat_NarratesExactTableAndLocalizesFxErrors()
    {
        using var client = new Planner("{}", "none");
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b.UseSetting("Rag:EnableAgentPlanner", "false")
            .UseSetting("Rag:FullContextMaxTokens", "0").ConfigureTestServices(s =>
            {
                s.AddKeyedSingleton<IChatClient>("bounded-retry", client);
                s.AddSingleton<IChatClient>(client);
            }));
        using var services = app.Services.CreateScope();
        var sp = services.ServiceProvider;
        var store = sp.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();

        var doc = new KnowledgeDocument
        {
            FileName = "prices.xlsx", ContentHash = "prices", ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            TenantId = book.TenantId, NotebookId = book.Id, Status = DocumentStatus.Indexed
        };
        var rootNode = DocumentTreeBuilder.CreateRoot(doc);
        doc.Nodes.Add(rootNode);
        doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = rootNode.Id, Content = "Price table" });
        await store.SaveAsync(doc);

        // 1) Exact table calculation on non-Mock provider flows through chat.answer via <table_calculation>.
        var tableChat = ActivatorUtilities.CreateInstance<RagChatService>(sp, new Table(doc.Id));
        var tableTokens = new System.Text.StringBuilder();
        await foreach (var item in tableChat.StreamAnswerAsync(new ChatRequest("SUM(Price)", NotebookId: book.Id, DocumentIds: [doc.Id]), "OpenAI"))
            if (item.Type == "token" && item.Delta is not null) tableTokens.Append(item.Delta);

        Assert.Contains("<table_calculation>", client.Evidence);
        Assert.Contains("SUM(Price) = 12.34", client.Evidence);
        Assert.Equal("Result [1]", tableTokens.ToString());

        // 2) FX date error in Vietnamese chat returns natural guidance instead of raw DSL code.
        var fxChat = ActivatorUtilities.CreateInstance<RagChatService>(sp, new FxErrorTable());
        var fxTokens = new System.Text.StringBuilder();
        await foreach (var item in fxChat.StreamAnswerAsync(new ChatRequest("Tổng giá sang VND ngày 29-12-2026", NotebookId: book.Id, DocumentIds: [doc.Id]), "OpenAI"))
            if (item.Type == "token" && item.Delta is not null) fxTokens.Append(item.Delta);

        Assert.DoesNotContain("invalid_fx_date:", fxTokens.ToString());
        Assert.Contains("YYYY-MM-DD", fxTokens.ToString());
    }
}
