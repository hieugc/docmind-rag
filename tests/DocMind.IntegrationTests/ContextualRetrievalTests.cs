using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocMind.IntegrationTests;

public sealed class ContextualRetrievalTests
{
    [Theory]
    [InlineData("Tei", "ok")]
    [InlineData("Cohere", "ok")]
    [InlineData("Jina", "ok")]
    [InlineData("Tei", "timeout")]
    [InlineData("Tei", "duplicate")]
    [InlineData("Jina", "invalid")]
    [InlineData("Cohere", "outOfRange")]
    public async Task RerankingIsScopedAndFallsBackToOriginalCandidates(string api, string scenario)
    {
        var handler = new ScriptedHandler(api, scenario);
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b.UseSetting("Rerank:Provider", "CrossEncoder")
            .UseSetting("Rerank:Api", api).UseSetting("Rerank:Endpoint", "https://fixture.test/rerank")
            .UseSetting("Rerank:Model", "fake").UseSetting("Rerank:TimeoutMs", "200")
            .ConfigureTestServices(s => s.AddHttpClient("CrossEncoder").ConfigurePrimaryHttpMessageHandler(() => handler)));
        using var scope = factory.Services.CreateScope();
        var ranker = scope.ServiceProvider.GetRequiredService<IReranker>();
        Assert.True(ranker.IsEnabled);
        var candidates = new[] { "one", "two" }.Select((text, i) => new RetrievalResult(
            Guid.NewGuid(), Guid.NewGuid(), "private.pdf", i, text, null, 1, 1, 0, 1)).ToArray();
        var result = await ranker.RerankAsync("question", candidates, 2);
        Assert.Equal(scenario != "ok", result.FallbackUsed);
        Assert.Equal(scenario == "ok", result.Reranked);
        Assert.Same(candidates[scenario == "ok" ? 1 : 0], result.Results[0]);
        Assert.Equal(1, handler.Calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ranker.RerankAsync("q", candidates, 2, new CancellationToken(true)));
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("duplicate")]
    public async Task EvaluatorPreservesHybridRankingOnInvalidScores(string scenario)
    {
        var handler = new ScriptedHandler("Tei", scenario);
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b.UseSetting("Rerank:Provider", "CrossEncoder")
            .UseSetting("Rerank:Endpoint", "https://fixture.test/rerank")
            .ConfigureTestServices(s => s.AddHttpClient("CrossEncoder").ConfigurePrimaryHttpMessageHandler(() => handler)));
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var ingestion = services.GetRequiredService<DocumentIngestionService>();
        var notebook = (await services.GetRequiredService<IDocumentStore>().EnsureDefaultNotebookAsync()).Id;
        foreach (var text in new[] { "one", "two" })
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            await ingestion.IngestAsync(new MemoryStream(bytes), text + ".txt", "text/plain", bytes.Length, notebook);
        }
        var evaluator = services.GetRequiredService<RetrievalEvaluator>();
        EvalQuery[] queries = [new("one", "one.txt", ["one"])];
        var baseline = await evaluator.EvaluateAsync(queries, 2, pipeline: EvaluationPipeline.HybridRrf, notebookId: notebook);
        Assert.Equal(0, handler.Calls);
        var reranked = await evaluator.EvaluateAsync(queries, 2, pipeline: EvaluationPipeline.TreeRerank, notebookId: notebook);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, baseline.RecallAtK);
        Assert.Equal(1, baseline.MeanReciprocalRank);
        Assert.Equal(1, reranked.RecallAtK);
        Assert.Equal(scenario == "ok" ? 0.5 : 1, reranked.MeanReciprocalRank);
        Assert.Equal(scenario == "ok" ? 0 : 1, reranked.RerankFallbackCases);
        Assert.True(reranked.AvgRetrievalMs >= 0);
        Assert.Null(reranked.CitationAccuracy);
    }

    [Fact]
    public async Task ContextAffectsTheEmbeddingOnlyIncludingEdits()
    {
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b.UseSetting("Embedding:ContextualPrefix", "true"));
        using var scope = factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var bytes = IngestionSecurityTests.CreateHybridPdf();
        var doc = (await ingestion.IngestAsync(new MemoryStream(bytes), "context.pdf", "application/pdf", bytes.Length)).Document;
        using var generator = new MockEmbeddingGenerator();
        var native = Assert.Single(await store.ListChunksByDocumentAsync(doc.Id), c => !c.IsOcr);
        await Check(native);
        await Check((await ingestion.ReindexChunkAsync(native.Id, "edited evidence", true))!);
        var refreshed = await ingestion.ReOcrPageAsync(doc.Id, 1);
        await Check(Assert.Single(refreshed!.UpdatedChunks));
        async Task Check(DocMind.Domain.Entities.DocumentChunk chunk)
        {
            var prefix = $"[context.pdf | Page 1 | {chunk.SectionTitle}]";
            Assert.DoesNotContain(prefix, chunk.Content);
            var expected = await generator.GenerateVectorAsync(prefix + "\n" + chunk.Content);
            var stored = await store.GetAsync(doc.Id);
            Assert.Equal(expected.ToArray(), stored!.Chunks.Single(c => c.Id == chunk.Id).Embedding);
        }
    }

    [Theory]
    [InlineData("40000", true, 0)]
    [InlineData("5", false, 1)]
    public async Task FullContextFastPathRoutesByScopedTokenBudgetAndPreservesBboxCitations(
        string maxTokens, bool expectFullContext, int expectedRerankCalls)
    {
        var embeddings = new CountingEmbeddingGenerator();
        var reranker = new SpyReranker();
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b
            .UseSetting("Rag:FullContextMaxTokens", maxTokens)
            .ConfigureTestServices(s =>
            {
                s.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
                s.AddSingleton<IReranker>(reranker);
            }));
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
        var pdfBytes = AdaptivePdfTests.TwoHybridPages();
        var doc = (await ingestion.IngestAsync(new MemoryStream(pdfBytes), "fastpath.pdf", "application/pdf", pdfBytes.Length)).Document;
        var tree = await client.GetFromJsonAsync<JsonElement>($"/api/documents/{doc.Id}/tree");
        var firstPageNode = tree.GetProperty("nodes").EnumerateArray()
            .First(n => n.GetProperty("nodeType").GetString() == "Page" && n.GetProperty("title").GetString() == "Page 1")
            .GetProperty("id").GetGuid();

        embeddings.Calls = 0;
        reranker.Calls = 0;

        using var chat = await client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("Summarize page one diagram and text", NotebookId: doc.NotebookId, SelectedNodeIds: [firstPageNode]));
        chat.EnsureSuccessStatusCode();
        var raw = await chat.Content.ReadAsStringAsync();
        var events = raw.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal))
            .Select(l => JsonSerializer.Deserialize<JsonElement>(l[5..])).ToArray();
        var citationsEvent = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations");
        var metrics = citationsEvent.GetProperty("metrics");

        Assert.Equal(expectedRerankCalls, reranker.Calls);
        Assert.Equal(expectedRerankCalls, embeddings.Calls);
        Assert.Equal(expectFullContext, metrics.TryGetProperty("fullContextUsed", out var fc) && fc.GetBoolean());
        var citations = citationsEvent.GetProperty("citations").EnumerateArray().ToArray();
        Assert.NotEmpty(citations);
        Assert.All(citations, c => Assert.Equal(1, c.GetProperty("pageNumber").GetInt32()));
        Assert.Contains(citations, c => c.GetProperty("sourceMeta").ValueKind == JsonValueKind.Object
            && c.GetProperty("sourceMeta").TryGetProperty("bbox", out var bbox) && bbox.GetArrayLength() == 4);
    }

    private sealed class CountingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly MockEmbeddingGenerator _inner = new(1536);
        public int Calls;

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return await _inner.GenerateAsync(values, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);
        public void Dispose() => _inner.Dispose();
    }

    private sealed class SpyReranker : IReranker
    {
        public int Calls;
        public bool IsEnabled => true;

        public Task<RerankOutcome> RerankAsync(string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new RerankOutcome(candidates.Take(topK).ToArray(), 1, true, false));
        }
    }

    [Fact]
    public void RerankEndpointSelectsCrossEncoderWhenProviderIsUnset()
    {
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b
            .UseSetting("Rerank:Endpoint", "https://fixture.test/rerank"));
        using var scope = factory.Services.CreateScope();
        var ranker = scope.ServiceProvider.GetRequiredService<IReranker>();
        Assert.IsType<HttpCrossEncoderReranker>(ranker);
    }

    [Fact]
    public async Task DocumentIngestion_SubBatchesChunks_AndClampsOversizedEmbeddingInputOnly()
    {
        var recorder = new RecordingEmbeddingGenerator();
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b
            .UseSetting("Ingestion:ChunkMaxChars", "1200")
            .UseSetting("Ingestion:ChunkOverlapChars", "0")
            .UseSetting("Embedding:MaxBatchInputs", "2")
            .UseSetting("Embedding:MaxBatchTokens", "10000")
            .UseSetting("Embedding:MaxInputTokens", "256")
            .ConfigureTestServices(s =>
            {
                s.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                s.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(recorder);
            }));
        using var scope = factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();

        var paragraph = string.Join(" ", Enumerable.Repeat("embedding", 110)); // 1099 ASCII chars (~367 est. tokens > 256)
        var markdown = string.Join("\n\n", Enumerable.Range(1, 5).Select(i => $"# Section {i}\n\n{paragraph}"));
        var bytes = System.Text.Encoding.UTF8.GetBytes(markdown);

        var outcome = await ingestion.IngestAsync(new MemoryStream(bytes), "batched.md", "text/markdown", bytes.Length);
        var doc = outcome.Document;

        var stored = await store.GetAsync(doc.Id);
        Assert.NotNull(stored);
        var chunks = stored!.Chunks;
        Assert.Equal(5, chunks.Count);
        Assert.All(chunks, c =>
        {
            Assert.True(c.Content.Length >= 1000, $"Expected stored chunk content to remain untruncated, got {c.Content.Length}");
            Assert.NotNull(c.Embedding);
            Assert.Equal(1536, c.Embedding!.Length);
        });

        // Summary service may add batched calls after initial chunk embedding; take the ingestion batches matching our 5 chunks.
        var totalEmbedded = recorder.Batches.Sum(batch => batch.Count);
        Assert.True(totalEmbedded >= 5);
        Assert.True(recorder.Batches.Count >= 3, $"Expected sub-batched GenerateAsync calls, got {recorder.Batches.Count}");
        Assert.All(recorder.Batches, batch => Assert.InRange(batch.Count, 1, 2));
        Assert.All(recorder.Batches.SelectMany(b => b), input => Assert.True(input.Length <= 768, $"Expected input clamped <= 768 ASCII chars, got {input.Length}"));
    }

    [Fact]
    public async Task DocumentTreeSummary_BatchesPendingSummaryEmbeddings_InsteadOfPerNodeCalls()
    {
        var recorder = new RecordingEmbeddingGenerator();
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b
            .UseSetting("Embedding:MaxBatchInputs", "2")
            .ConfigureTestServices(s =>
            {
                s.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                s.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(recorder);
            }));
        using var scope = factory.Services.CreateScope();
        var summaryService = scope.ServiceProvider.GetRequiredService<DocumentTreeSummaryService>();

        var doc = new DocMind.Domain.Entities.KnowledgeDocument
        {
            FileName = "tree-batch.md",
            ContentType = "text/markdown",
            ContentHash = "tree-batch"
        };
        var docRoot = DocumentTreeBuilder.CreateRoot(doc);
        var children = Enumerable.Range(1, 3).Select(i => new DocMind.Domain.Entities.DocumentNode
        {
            Id = Guid.NewGuid(),
            TenantId = doc.TenantId,
            NotebookId = doc.NotebookId,
            DocumentId = doc.Id,
            ParentId = docRoot.Id,
            Path = $"doc.sec_{i}",
            NodeType = DocMind.Domain.Entities.DocumentNodeType.Section,
            Title = $"Section {i}",
            Depth = 1,
            OrderIndex = i - 1
        }).ToArray();
        DocMind.Domain.Entities.DocumentNode[] nodes = [docRoot, .. children];
        var chunks = children.Select((c, i) => new DocMind.Domain.Entities.DocumentChunk
        {
            DocumentId = doc.Id,
            ChunkIndex = i,
            NodeId = c.Id,
            Content = $"Evidence body for section {i + 1}."
        }).ToArray();

        recorder.Batches.Clear();
        var summarized = await summaryService.SummarizeAsync(nodes, chunks);

        Assert.Equal(4, summarized.Count);
        Assert.All(summarized, n =>
        {
            Assert.False(string.IsNullOrWhiteSpace(n.SummaryText));
            Assert.NotNull(n.SummaryEmbedding);
            Assert.Equal(1536, n.SummaryEmbedding!.Length);
        });
        // 4 summary nodes with MaxBatchInputs = 2 must run in 2 batched calls ([2, 2]) rather than 4 sequential calls.
        Assert.Equal([2, 2], recorder.Batches.Select(b => b.Count).ToArray());
    }

    private sealed class RecordingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly MockEmbeddingGenerator _inner = new(1536);
        public List<IReadOnlyList<string>> Batches { get; } = [];

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var materialized = values.ToArray();
            lock (Batches) Batches.Add(materialized);
            return await _inner.GenerateAsync(materialized, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);
        public void Dispose() => _inner.Dispose();
    }

    private sealed class ScriptedHandler(string api, string scenario) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var data = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("private.pdf", data);
            using var body = JsonDocument.Parse(data);
            Assert.Equal("two", body.RootElement.GetProperty(api == "Tei" ? "texts" : "documents")[1].GetString());
            if (scenario == "timeout") await Task.Delay(Timeout.Infinite, ct);
            var score = api == "Tei" ? "score" : "relevance_score";
            var first = scenario == "duplicate" ? 0 : scenario == "outOfRange" ? 3 : 1;
            var scores = $$"""[{"index":0,"{{score}}":0.1},{"index":{{first}},"{{score}}":0.9}]""";
            var payload = scenario == "invalid" ? "[]" : api == "Tei" ? scores : "{\"results\":" + scores + "}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) };
        }
    }
}
