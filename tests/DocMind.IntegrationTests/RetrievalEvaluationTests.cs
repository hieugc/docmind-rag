using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class RetrievalEvaluationTests
{
    private static async Task<KnowledgeDocument> Seed(IDocumentStore store, Notebook book, string name, string text, string? summary = null, bool truncated = false, string? neighbor = null)
    {
        var doc = new KnowledgeDocument
        {
            FileName = name, ContentHash = name, ContentType = "test", TenantId = book.TenantId,
            NotebookId = book.Id, Status = DocumentStatus.Indexed,
            OriginalPageCount = truncated ? 50 : null, IndexedPageCount = truncated ? 20 : null
        };
        var node = DocumentTreeBuilder.CreateRoot(doc) with { SummaryText = summary };
        doc.Nodes.Add(node);
        doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = node.Id, PageNumber = 1, Content = text });
        if (neighbor is not null)
            doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = node.Id, PageNumber = 1, ChunkIndex = 1, Content = neighbor });
        await store.SaveAsync(doc);
        return doc;
    }

    [PostgresFact]
    public async Task FullContextHasEvidenceButNoRankAndNoMrrDenominator()
    {
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b.UseSetting("Rag:FullContextMaxTokens", "40000"));
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var doc = await Seed(store, book, "quote.md", "SKU-100 per unit VAT 8%");
        var evaluator = scope.ServiceProvider.GetRequiredService<RetrievalEvaluator>();
        var report = await evaluator.EvaluateAsync([new("Find VAT", doc.FileName, ["VAT"])],
            topK: 3, pipeline: EvaluationPipeline.FullPipeline, notebookId: book.Id);

        var result = Assert.Single(report.Cases);
        Assert.Equal("FullContext", result.Tier);
        Assert.False(result.HitAtK);
        Assert.Equal(0, report.MeanReciprocalRank);
        var json = JsonSerializer.SerializeToElement(report, JsonSerializerOptions.Web);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("retrieval").GetProperty("mrrAtK").GetProperty("value").ValueKind);
    }
    [PostgresFact]
    public async Task RestAndStreamPreserveVersionedMetricsAndReloadLegacyRuns()
    {
        using var app = new DocMindWebFactory();
        using var client = app.CreateClient();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var doc = await Seed(store, book, "quote.md", "SKU-100 per unit quartz VAT 8%");
        var legacy = new EvalRun
        {
            Provider = "Mock", TopK = 3, RecallAtK = 1, MeanReciprocalRank = 1,
            ReportJson = """
                {"totalQueries":1,"topK":3,"recallAtK":1,"meanReciprocalRank":1,"avgRetrievalMs":0,
                 "cases":[{"query":"old","expectedSourceFile":"quote.md","hitAtK":true,"reciprocalRank":1,
                 "retrievalMs":0,"topSources":["quote.md"]}]}
                """
        };
        await store.SaveEvalRunAsync(legacy);

        object[] payload = [
            new { query = "quartz", requiredSources = new[] { new EvalSource(doc.Id, 1, [new("VAT 8%", doc.Chunks[0].Id, 1)]) } },
            new { query = "quartz", requiredSources = new[] { new EvalSource(doc.Id, 2) } },
            new { query = "quartz", expectRefusal = true, requiredSources = Array.Empty<EvalSource>() }
        ];
        var options = $"?pipeline=HybridRrf&topK=3&notebookId={book.Id}";
        using var rest = await client.PostAsJsonAsync("/api/eval/run" + options, payload);
        rest.EnsureSuccessStatusCode();
        var report = await rest.Content.ReadFromJsonAsync<EvalReport>();
        var summary = Assert.IsType<EvalRetrievalSummary>(report!.Retrieval);
        Assert.Equal(2, summary.Version);
        Assert.Equal(new EvalMetric(0.5, 2), summary.RecallAtK);
        Assert.Equal(new EvalMetric(0.5, 2), summary.MrrAtK);
        Assert.Equal(new EvalMetric(1, 1), summary.FactCoverage);
        Assert.Equal(new EvalMetric(0, 1), summary.RefusalAccuracy);
        Assert.Null(report.Cases[2].Retrieval!.Ranking);
        Assert.Empty(report.Cases[0].ExpectedSourceFile);

        using var stream = await client.PostAsJsonAsync("/api/eval/run/stream" + options, payload);
        stream.EnsureSuccessStatusCode();
        var events = (await stream.Content.ReadAsStringAsync()).Split('\n')
            .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line[5..])).ToArray();
        var progress = events.Where(e => e.GetProperty("type").GetString() == "progress").ToArray();
        Assert.Equal(3, progress.Length);
        var done = Assert.Single(events, e => e.GetProperty("type").GetString() == "done").GetProperty("report");
        Assert.Equal(summary, done.GetProperty("retrieval").Deserialize<EvalRetrievalSummary>(JsonSerializerOptions.Web));
        for (var n = 0; n < progress.Length; n++)
            Assert.True(JsonElement.DeepEquals(progress[n].GetProperty("case").GetProperty("retrieval"),
                done.GetProperty("cases")[n].GetProperty("retrieval")));
        var runs = await client.GetFromJsonAsync<JsonElement[]>("/api/eval/runs");
        Assert.Equal(3, runs!.Length);
        JsonElement Reload(Guid id) => Assert.Single(runs, r => r.GetProperty("id").GetGuid() == id).GetProperty("report");
        Assert.True(JsonElement.DeepEquals(done, Reload(done.GetProperty("runId").GetGuid())));
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(report, JsonSerializerOptions.Web), Reload(report.RunId!.Value)));
        var old = Reload(legacy.Id).Deserialize<EvalReport>(JsonSerializerOptions.Web)!;
        Assert.Null(old.Retrieval);
        Assert.Null(Assert.Single(old.Cases).Retrieval);
        Assert.Equal(1, old.MeanReciprocalRank);
    }

    [PostgresFact]
    public async Task InvalidExpectationsAreRejectedBeforeRestOrStreaming()
    {
        using var app = new DocMindWebFactory();
        using var client = app.CreateClient();
        var id = Guid.NewGuid();
        EvalSource[][] invalid = [
            [new(id, 1), new(id, 1)], [new(id, 0)], [new(Guid.Empty, 1)],
            [new(id, 1, [new("  ")])], [new(id, 1, [new("VAT", Page: 0)])]
        ];
        foreach (var sources in invalid)
        {
            foreach (var url in new[] { "/api/eval/run", "/api/eval/run/stream" })
            {
                using var res = await client.PostAsJsonAsync(url, new[] { new { query = "quartz", requiredSources = sources } });
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            }
        }
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>("/api/eval/runs"))!);
    }

    private sealed class Chat(string plan, string rewrite = "cobalt") : DelegatingChatClient(new MockChatClient())
    {
        public int Plans { get; private set; }
        public int Rewrites { get; private set; }
        public List<string> References { get; } = [];

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var reference = messages.ElementAt(1).Text;
            string reply;
            if (reference.StartsWith("<reference_data>", StringComparison.Ordinal))
            {
                References.Add(reference);
                reply = "VAT 8% [1]";
            }
            else if (options?.Tools is { Count: > 0 })
            {
                Plans++;
                reply = plan;
            }
            else
            {
                Rewrites++;
                reply = JsonSerializer.Serialize(new { query = rewrite });
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            References.Add(messages.ElementAt(1).Text);
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }
    }

    private static (RagChatService Rag, RetrievalEvaluator Evaluator) Services(IServiceProvider sp, Chat client,
        IParallelRetrieval? parallel = null, IReranker? reranker = null, IStructuredTableQueryService? table = null)
    {
        var store = sp.GetRequiredService<IDocumentStore>();
        var embeddings = sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
        var prompts = sp.GetRequiredService<PromptSession>();
        reranker ??= new NoOpReranker();
        var rag = new RagChatService(embeddings, client, store, reranker, sp.GetRequiredService<ITenantContext>(),
            prompts, (IDocumentTreeStore)store, tableQuery: table, agentPlanner: new AgentPlanner(client, prompts), parallel: parallel);
        return (rag, new RetrievalEvaluator(embeddings, store, reranker, prompts, client, sp.GetRequiredService<IGroundingJudge>(), rag));
    }

    private static async Task AssertChatParity(RagChatService rag, Chat client, Guid book, EvalCaseResult result)
    {
        var citations = new List<Citation>();
        var prompt = Assert.Single(client.References);
        var counts = (client.Plans, client.Rewrites);
        await foreach (var item in rag.StreamAnswerAsync(new ChatRequest(result.Query, TopK: 3, NotebookId: book), "Mock"))
        {
            Assert.NotEqual("error", item.Type);
            if (item.Citations is not null) citations.AddRange(item.Citations);
        }
        Assert.Equal(result.Retrieval!.Final.ChunkIds, citations.Select(c => c.ChunkId));
        Assert.Equal(Enumerable.Range(1, citations.Count), citations.Select(c => c.Index));
        Assert.Equal(2, client.References.Count);
        Assert.Equal(prompt, client.References.Last());
        Assert.Equal((counts.Plans * 2, counts.Rewrites * 2), (client.Plans, client.Rewrites));
    }

    [PostgresFact]
    public async Task CoverageRepairAddsMissingSourceOnlyToFinalEvidenceAndKeepsChatOrder()
    {
        using var app = new DocMindWebFactory();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var a = await Seed(store, book, "a.pdf", "SKU-100 per unit quartz VAT 8%");
        var b = await Seed(store, book, "b.pdf", "SKU-100 per unit quartz VAT 8%");
        var c = await Seed(store, book, "c.pdf", "SKU-100 per unit cobalt");
        using var client = new Chat("""{"steps":[{"tool":"search_documents","query":"quartz"}],"requireCoverage":true}""");
        var (rag, evaluator) = Services(scope.ServiceProvider, client);
        var query = new EvalQuery("Compare SKU-100", "", [], RequiredSources:
            [new(a.Id, 1, [new("VAT 8%")]), new(b.Id, 1, [new("VAT 8%")]), new(c.Id, 1, [new("VAT 8%")])]);
        var report = await evaluator.EvaluateAsync([query], 3, pipeline: EvaluationPipeline.FullPipeline, notebookId: book.Id);
        var result = Assert.Single(report.Cases);
        var score = result.Retrieval!;
        Assert.Equal((1, 1), (client.Plans, client.Rewrites));
        Assert.Equal(2d / 3, score.Ranking!.RecallAtK);
        Assert.Equal(2d / 3, score.BeforeRecovery.SourceCoverage);
        Assert.Equal(1, score.Final.SourceCoverage);
        Assert.Equal(2d / 3, score.Final.FactCoverage);
        Assert.Equal(1, score.RecoveryCoverage);
        Assert.DoesNotContain("c.pdf", result.TopSources);
        var repair = Assert.Single(score.Steps, s => s.Round == 2);
        Assert.Equal("crag", repair.Tool);
        Assert.Null(repair.Ranking);
        Assert.Equal(c.Chunks[0].Id, Assert.Single(repair.Evidence.ChunkIds));
        await AssertChatParity(rag, client, book.Id, result);
    }

    [PostgresFact]
    public async Task OverviewAndUnresolvedCoverageUseChatSummaryAndNoticesWithoutGivingProofChunksCredit()
    {
        using var app = new DocMindWebFactory();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var a = await Seed(store, book, "a.pdf", "quartz privateproof", "Public synopsis", truncated: true);
        await Seed(store, book, "b.pdf", "cobalt", "Other synopsis");
        using var overview = new Chat("{}");
        var (rag, evaluator) = Services(scope.ServiceProvider, overview);
        var query = new EvalQuery("Trong các file mình tải lên có những gì? Tóm tắt chủ đề từng file.", "", [],
            RequiredSources: [new(a.Id, 1, [new("privateproof")])]);
        var result = Assert.Single((await evaluator.EvaluateAsync([query], 3, pipeline: EvaluationPipeline.FullPipeline,
            notebookId: book.Id)).Cases);
        Assert.Null(result.Retrieval!.Ranking);
        Assert.Equal(0, result.Retrieval.Final.FactCoverage);
        Assert.Contains("Public synopsis", Assert.Single(overview.References));
        Assert.DoesNotContain("privateproof", overview.References[0]);
        Assert.Contains("<demo_limit_notice", overview.References[0]);
        await AssertChatParity(rag, overview, book.Id, result);

        using var missing = new Chat("""{"steps":[{"tool":"search_documents","query":"quartz"}],"requireCoverage":true}""", "unfindable");
        (rag, evaluator) = Services(scope.ServiceProvider, missing);
        result = Assert.Single((await evaluator.EvaluateAsync([new("Find quotes", "a.pdf", [])], 3,
            pipeline: EvaluationPipeline.FullPipeline, notebookId: book.Id)).Cases);
        Assert.Contains("<coverage_notice>", Assert.Single(missing.References));
        Assert.Contains("b.pdf", missing.References[0]);
        Assert.Contains("<demo_limit_notice", missing.References[0]);
        await AssertChatParity(rag, missing, book.Id, result);
    }

    private sealed class ReversedBranches(IParallelRetrieval inner) : IParallelRetrieval, IDisposable
    {
        private readonly SemaphoreSlim _second = new(0, 1);
        public void Dispose() => _second.Dispose();
        public List<string> Completed { get; } = [];

        public async Task<RetrievalBranch> SearchAsync(string query, RetrievalScope scope, int topK, CancellationToken ct)
        {
            var result = await inner.SearchAsync(query, scope, topK, ct);
            if (query == "quartz") Assert.True(await _second.WaitAsync(TimeSpan.FromSeconds(10), ct));
            Completed.Add(query);
            if (query == "cobalt") _second.Release();
            return result;
        }
    }

    [PostgresFact]
    public async Task ParallelAndSequentialFusionMatchWhenSecondBranchCompletesFirst()
    {
        using var app = new DocMindWebFactory();
        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var a = await Seed(store, book, "a.pdf", "SKU-100 per unit quartz", neighbor: "VAT 8%");
        var b = await Seed(store, book, "b.pdf", "SKU-100 per unit cobalt");
        using var parallel = new ReversedBranches(sp.GetRequiredService<IParallelRetrieval>());
        var query = new EvalQuery("Compare offers", "", [], RequiredSources:
            [new(a.Id, 1, [new("VAT 8%")]), new(b.Id, 1, [new("cobalt")])]);
        const string plan = """{"steps":[{"tool":"search_documents","queries":["quartz","cobalt"]}]}""";
        async Task<EvalCaseResult> Run(IParallelRetrieval? fanout)
        {
            using var client = new Chat(plan);
            var (rag, evaluator) = Services(sp, client, fanout);
            var report = await evaluator.EvaluateAsync([query], 3, pipeline: EvaluationPipeline.FullPipeline, notebookId: book.Id);
            var result = Assert.Single(report.Cases);
            var score = result.Retrieval!;
            Assert.Equal([a.Chunks[0].Id, b.Chunks[0].Id], score.Ranking!.Direct.ChunkIds);
            Assert.Equal(0.5, score.Ranking.RrAtK);
            Assert.Equal(0.5, score.Ranking.Direct.FactCoverage);
            Assert.Equal(1, score.Final.FactCoverage);
            await AssertChatParity(rag, client, book.Id, result);
            return result;
        }

        var sequential = await Run(null);
        var concurrent = await Run(parallel);
        Assert.Equal(["cobalt", "quartz", "cobalt", "quartz"], parallel.Completed);
        Assert.Equal(sequential.TopSources, concurrent.TopSources);
        Assert.Equal(sequential.Retrieval!.Final.ChunkIds, concurrent.Retrieval!.Final.ChunkIds);
    }

    private sealed class Tables(KnowledgeDocument doc) : IStructuredTableQueryService
    {
        public Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default)
            => Task.FromResult<StructuredTableAnswer?>(new("Total 100 [1]", [DocumentTreeContext.AsEvidence(doc, doc.Chunks[0])]));
    }

    private sealed class Fallback : IReranker
    {
        public bool IsEnabled => true;
        public int Calls { get; private set; }
        public Task<RerankOutcome> RerankAsync(string query, IReadOnlyList<RetrievalResult> candidates, int topK,
            CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new RerankOutcome(candidates.Take(topK).ToArray(), 1, false, true));
        }
    }

    [PostgresFact]
    public async Task ExactTableHasNoRankWhileMixedSearchRetainsRerankerFallback()
    {
        using var app = new DocMindWebFactory();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var a = await Seed(store, book, "a.xlsx", "price 100");
        var b = await Seed(store, book, "b.pdf", "quartz");
        var fallback = new Fallback();
        var table = new Tables(a);
        var query = new EvalQuery("Total and terms", "", [], RequiredSources: [new(a.Id, 1), new(b.Id, 1)]);
        using var exact = new Chat("""{"steps":[{"tool":"query_tables"}]}""");
        var (_, evaluator) = Services(scope.ServiceProvider, exact, reranker: fallback, table: table);
        var report = await evaluator.EvaluateAsync([query], 3, pipeline: EvaluationPipeline.FullPipeline, notebookId: book.Id);
        Assert.Equal("ExactTable", report.Cases[0].Tier);
        Assert.Equal(new EvalMetric(null, 0), report.Retrieval!.RecallAtK);
        Assert.Equal(new EvalMetric(null, 0), report.Retrieval.MrrAtK);
        Assert.Equal(new EvalMetric(0.5, 1), report.Retrieval.SourceCoverage);
        Assert.Empty(exact.References);
        Assert.Equal(0, fallback.Calls);

        using var mixed = new Chat("""{"steps":[{"tool":"query_tables"},{"tool":"search_documents","query":"quartz"}]}""");
        var (rag, mixedEvaluator) = Services(scope.ServiceProvider, mixed, reranker: fallback, table: table);
        report = await mixedEvaluator.EvaluateAsync([query], 3, pipeline: EvaluationPipeline.FullPipeline, notebookId: book.Id);
        var result = Assert.Single(report.Cases);
        Assert.Equal(1, fallback.Calls);
        Assert.Equal(1, report.RerankFallbackCases);
        Assert.True(result.RerankFallback);
        Assert.Equal(new EvalMetric(0.5, 1), report.Retrieval!.RecallAtK);
        Assert.Equal(new EvalMetric(1, 1), report.Retrieval.SourceCoverage);
        Assert.Equal(["b.pdf"], result.TopSources);
        Assert.Contains("<table_calculation>", Assert.Single(mixed.References));
        await AssertChatParity(rag, mixed, book.Id, result);
        Assert.Equal(2, fallback.Calls);
    }

    [PostgresFact]
    public async Task FactAtEightPercentDoesNotMatchEighteenPercentOrAnotherNotebook()
    {
        using var app = new DocMindWebFactory();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var other = new Notebook { Title = "Other", TenantId = book.TenantId };
        await store.SaveNotebookAsync(other);
        var doc = await Seed(store, book, "quote.md", "quartz VAT 18%");
        var outside = await Seed(store, other, "quote.md", "quartz VAT 8%");
        var evaluator = scope.ServiceProvider.GetRequiredService<RetrievalEvaluator>();
        var report = await evaluator.EvaluateAsync([new("quartz", "", [], RequiredSources:
            [new(doc.Id, 1, [new("8%")]), new(outside.Id, 1, [new("8%")])])],
            3, pipeline: EvaluationPipeline.HybridRrf, notebookId: book.Id);
        var score = Assert.Single(report.Cases).Retrieval!;
        Assert.Equal(0.5, score.Ranking!.RecallAtK);
        Assert.Equal(0, score.Ranking.RrAtK);
        Assert.Equal(0, score.Final.FactCoverage);
        Assert.Equal([doc.Chunks[0].Id], score.Final.ChunkIds);
    }

    [PostgresFact]
    public async Task V4Review_FullPipeline_MissingEvidenceUsesSamePromptAsChat()
    {
        using var app = new DocMindWebFactory();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var doc = await Seed(store, book, "a.pdf", "quartz");
        using var client = new Chat("""{"steps":[{"tool":"search_documents","query":"quartz"}]}""");
        var (rag, evaluator) = Services(scope.ServiceProvider, client);
        var result = Assert.Single((await evaluator.EvaluateAsync([new("Find VAT for quartz", doc.FileName, [])],
            3, pipeline: EvaluationPipeline.FullPipeline, notebookId: book.Id)).Cases);
        await AssertChatParity(rag, client, book.Id, result);
    }
}
