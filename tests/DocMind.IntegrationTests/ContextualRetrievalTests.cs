using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Persistence;
using DocMind.Infrastructure.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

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
    public async Task CrossEncoder_IncludesSafeStructuralPathAndSectionWithoutLeakingFileName()
    {
        string[]? capturedTexts = null;
        string? rawPayload = null;
        var handler = new CaptureTeiHandler(body =>
        {
            rawPayload = body;
            using var doc = JsonDocument.Parse(body);
            capturedTexts = doc.RootElement.GetProperty("texts").EnumerateArray().Select(e => e.GetString()!).ToArray();
        });
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b
            .UseSetting("Rerank:Provider", "CrossEncoder")
            .UseSetting("Rerank:Api", "Tei")
            .UseSetting("Rerank:Endpoint", "https://fixture.test/rerank")
            .ConfigureTestServices(s => s.AddHttpClient("CrossEncoder").ConfigurePrimaryHttpMessageHandler(() => handler)));
        using var scope = factory.Services.CreateScope();
        var ranker = scope.ServiceProvider.GetRequiredService<IReranker>();

        var xmlCandidate = new RetrievalResult(
            Guid.NewGuid(), Guid.NewGuid(), "secret-invoice.xml", 1,
            "Network cable", "Name", null, 0.8, 0, 0.8,
            SourceMeta: new DocumentSourceMeta(Xpath: "/*[local-name()='Invoice' and namespace-uri()='urn:test']/*[local-name()='InvoiceLine'][5]/*[local-name()='Item']/*[local-name()='Name']"));
        var tableCandidate = new RetrievalResult(
            Guid.NewGuid(), Guid.NewGuid(), "secret-report.docx", 2,
            "| Books | 1 |", "Tables", null, 0.7, 0, 0.7);
        var plainCandidate = new RetrievalResult(
            Guid.NewGuid(), Guid.NewGuid(), "secret-plain.txt", 3,
            "plain body", null, null, 0.6, 0, 0.6);

        await ranker.RerankAsync("What Cat5 item appears on InvoiceLine 5?", [xmlCandidate, tableCandidate, plainCandidate], 3);

        Assert.NotNull(capturedTexts);
        Assert.DoesNotContain("secret-invoice.xml", rawPayload);
        Assert.DoesNotContain("secret-report.docx", rawPayload);
        Assert.DoesNotContain("secret-plain.txt", rawPayload);
        Assert.Contains("Invoice / InvoiceLine[5] / Item / Name", capturedTexts![0], StringComparison.Ordinal);
        Assert.Contains("Network cable", capturedTexts[0], StringComparison.Ordinal);
        Assert.StartsWith("[Tables]\n| Books | 1 |", capturedTexts[1], StringComparison.Ordinal);
        Assert.Equal("plain body", capturedTexts[2]);
    }

    private sealed class CaptureTeiHandler(Action<string> onBody) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            onBody(await request.Content!.ReadAsStringAsync(ct));
            const string payload = """[{"index":0,"score":0.9},{"index":1,"score":0.5},{"index":2,"score":0.1}]""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) };
        }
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

    [Fact]
    public async Task DocumentTreeSummary_RetriesRateLimitWithoutRestartingWholeTree()
    {
        var timer = new InstantTimerProvider();
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(timer);
        }));
        using var scope = factory.Services.CreateScope();

        var doc = new DocMind.Domain.Entities.KnowledgeDocument
        {
            FileName = "tree-retry.md",
            ContentType = "text/markdown",
            ContentHash = "tree-retry"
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

        var calls = 0;
        using var chat = new RateLimitedSummaryClient(() =>
        {
            calls++;
            if (calls == 2)
                throw new HttpRequestException("Gemini 15 RPM burst", null, HttpStatusCode.TooManyRequests);
            return "Grounded node summary.";
        });
        var summaryService = ActivatorUtilities.CreateInstance<DocumentTreeSummaryService>(
            scope.ServiceProvider, chat, new MockEmbeddingGenerator(1536), false);

        var summarized = await summaryService.SummarizeAsync(nodes, chunks);
        Assert.Equal(4, summarized.Count);
        Assert.All(summarized, n => Assert.False(string.IsNullOrWhiteSpace(n.SummaryText)));
        Assert.Equal(5, calls);
        Assert.Single(timer.Delays);
    }

    [Fact]
    public async Task DocumentTreeSummaryWorker_YieldsDuringActiveIngestionAndBacksOffOnRateLimit()
    {
        var timer = new InstantTimerProvider();
        var calls = 0;
        using var chat = new RateLimitedSummaryClient(() =>
        {
            calls++;
            if (calls <= 6)
                throw new HttpRequestException("Gemini 15 RPM saturated", null, HttpStatusCode.TooManyRequests);
            return "Worker recovered summary.";
        });

        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b
            .ConfigureTestServices(s =>
            {
                foreach (var d in s.Where(d => d.ServiceType == typeof(IHostedService)
                    && d.ImplementationType == typeof(DocumentTreeSummaryWorker)).ToArray())
                    s.Remove(d);
                s.RemoveAll<TimeProvider>();
                s.AddSingleton<TimeProvider>(timer);
                s.RemoveAll<IChatClient>();
                s.AddSingleton<IChatClient>(chat);
                s.AddKeyedSingleton<IChatClient>("bounded-retry", (_, _) => chat);
                s.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                s.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new MockEmbeddingGenerator(1536));
                s.RemoveAll<DocumentTreeSummaryService>();
                s.AddScoped<DocumentTreeSummaryService>(sp => new DocumentTreeSummaryService(
                    chat,
                    sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
                    useMock: false,
                    sp.GetRequiredService<PromptSession>(),
                    sp.GetService<EmbeddingPolicy>(),
                    sp.GetService<RagContextPolicy>(),
                    timeProvider: timer));
            }));

        Guid docId;
        Guid jobId;
        Guid tenantId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var sp = seedScope.ServiceProvider;
            tenantId = Guid.NewGuid();
            sp.GetRequiredService<MutableTenantContext>().Set(tenantId, null, "Admin", true);
            var store = sp.GetRequiredService<IDocumentStore>();
            var notebook = await store.EnsureDefaultNotebookAsync();

            var doc = new KnowledgeDocument
            {
                TenantId = tenantId,
                NotebookId = notebook.Id,
                FileName = "worker-backoff.md",
                ContentType = "text/markdown",
                ContentHash = Guid.NewGuid().ToString("N"),
                Status = DocumentStatus.Indexed,
                SummaryPending = true,
                ChunkCount = 1
            };
            var rootNode = DocumentTreeBuilder.CreateRoot(doc);
            doc.Nodes.Add(rootNode);
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id,
                ChunkIndex = 0,
                NodeId = rootNode.Id,
                Content = "Sample content awaiting background summary."
            });
            await store.SaveAsync(doc);

            var db = sp.GetRequiredService<DocMindDbContext>();
            var activeJob = new IngestionJob
            {
                TenantId = tenantId,
                NotebookId = notebook.Id,
                DocumentId = doc.Id,
                FileName = doc.FileName,
                ContentType = doc.ContentType,
                ContentHash = doc.ContentHash,
                StagingPath = "",
                Status = IngestionJobStatus.Processing
            };
            db.IngestionJobs.Add(activeJob);
            await db.SaveChangesAsync();
            docId = doc.Id;
            jobId = activeJob.Id;
        }

        var worker = new DocumentTreeSummaryWorker(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DocumentTreeSummaryWorker>.Instance,
            timer);

        // Active ingestion job must defer background tree summaries with 0 LLM calls.
        Assert.False(await worker.RunPendingPassAsync(CancellationToken.None));
        Assert.Equal(0, calls);

        using (var finishScope = factory.Services.CreateScope())
        {
            var db = finishScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var job = await db.IngestionJobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId);
            job.Status = IngestionJobStatus.Ready;
            await db.SaveChangesAsync();
        }

        // First exhausted pass (6 attempts inside DocumentTreeSummaryService) triggers a 15s worker cooldown.
        Assert.False(await worker.RunPendingPassAsync(CancellationToken.None));
        Assert.Equal(6, calls);

        // Subsequent poll inside cooldown window skips without touching the LLM.
        timer.Advance(TimeSpan.FromSeconds(5));
        Assert.False(await worker.RunPendingPassAsync(CancellationToken.None));
        Assert.Equal(6, calls);

        // After cooldown expires, worker retries cleanly and clears SummaryPending.
        timer.Advance(TimeSpan.FromSeconds(11));
        Assert.True(await worker.RunPendingPassAsync(CancellationToken.None));
        Assert.Equal(7, calls);

        using (var checkScope = factory.Services.CreateScope())
        {
            var sp = checkScope.ServiceProvider;
            sp.GetRequiredService<MutableTenantContext>().Set(tenantId, null, "Admin", true);
            var tree = await sp.GetRequiredService<IDocumentTreeStore>().GetTreeAsync(docId);
            Assert.NotNull(tree);
            Assert.False(tree!.Document.SummaryPending);
        }
    }

    [Fact]
    public async Task DocumentTreeSummary_ExtractsCategoryAndTagsIntoRootMetadata_WhilePreservingPlainText()
    {
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IChatClient>();
            s.AddSingleton<IChatClient>(new RootJsonSummaryClient());
        }));
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var treeService = new DocumentTreeSummaryService(
            sp.GetRequiredService<IChatClient>(),
            sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
            useMock: false,
            PromptBaselineTests.Session());

        var doc = new DocMind.Domain.Entities.KnowledgeDocument
        {
            FileName = "bond-report.pdf",
            ContentType = "application/pdf",
            ContentHash = "bond-hash"
        };
        var rootNode = DocumentTreeBuilder.CreateRoot(doc);
        var section = new DocMind.Domain.Entities.DocumentNode
        {
            Id = Guid.NewGuid(),
            TenantId = doc.TenantId,
            NotebookId = doc.NotebookId,
            DocumentId = doc.Id,
            ParentId = rootNode.Id,
            Path = $"{rootNode.Path}.sec_1",
            NodeType = DocMind.Domain.Entities.DocumentNodeType.Section,
            Title = "Chi tiết",
            Depth = 1,
            OrderIndex = 1
        };
        var chunk = new DocMind.Domain.Entities.DocumentChunk
        {
            DocumentId = doc.Id,
            ChunkIndex = 0,
            NodeId = section.Id,
            Content = "Tổng khối lượng trái phiếu phát hành năm 2025."
        };

        var summarized = await treeService.SummarizeAsync([rootNode, section], [chunk]);
        var updatedRoot = Assert.Single(summarized, n => n.NodeType == DocMind.Domain.Entities.DocumentNodeType.Document);
        var updatedSection = Assert.Single(summarized, n => n.NodeType == DocMind.Domain.Entities.DocumentNodeType.Section);

        Assert.Equal("Tóm tắt thị trường trái phiếu.", updatedRoot.SummaryText);
        Assert.Equal("Chi tiết mục 1.", updatedSection.SummaryText);
        var rootMeta = DocumentSourceMeta.Deserialize(updatedRoot.SourceMetaJson);
        Assert.Equal("Finance/Accounting", rootMeta?.Category);
        Assert.Contains("trái phiếu", rootMeta?.Tags ?? []);
    }

    private sealed class RootJsonSummaryClient() : DelegatingChatClient(new MockChatClient())
    {
        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var userText = messages.LastOrDefault()?.Text ?? "";
            var reply = userText.Contains("bond-report.pdf", StringComparison.Ordinal)
                ? """{"category":"Finance/Accounting","tags":["trái phiếu","2025"],"summary":"Tóm tắt thị trường trái phiếu."}"""
                : "Chi tiết mục 1.";
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
        }
    }

    private sealed class RateLimitedSummaryClient(Func<string> handler) : DelegatingChatClient(new MockChatClient())
    {
        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, handler())));
    }

    private sealed class InstantTimerProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        public List<TimeSpan> Delays { get; } = [];
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            _ = Task.Run(() => callback(state));
            return new NoOpTimer();
        }

        private sealed class NoOpTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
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
