using System.Collections.Frozen;
using System.Net;
using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Ocr;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocMind.IntegrationTests;

public sealed class OcrCacheAndReOcrTests
{
    [Fact]
    public async Task VisionBatchesFiguresAndEnforcesFileAndDailyLimitsBeforeProviderCalls()
    {
        var fakeChat = new CountingChatClient(
            """
            Results:
            ```json
            [{"image":2,"markdown":"Second","confidence":0.91},{"image":1,"markdown":"First","confidence":0.90}]
            ```
            End of transcription. ]
            """,
            """
            Result:
            ```json
            {"markdown":"Next day","confidence":0.98}
            ```
            End of transcription. }
            """);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 22, 23, 59, 0, TimeSpan.Zero));
        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton<TimeProvider>(clock);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<IngestionOptions>(o =>
        {
            o.MaxOcrPagesPerDay = 1;
            o.MaxOcrPagesPerFile = 1;
        });
        services.AddSingleton<IChatClient>(fakeChat);
        services.AddSingleton<VisionLlmOcrService>();
        await using var provider = services.BuildServiceProvider();
        var ocr = provider.GetRequiredService<VisionLlmOcrService>();
        var images = new[] { new OcrPageImageData([1], "image/png"), new OcrPageImageData([2], "image/png") };
        var uncached = new[] { new OcrPageImageData([3], "image/png") };
        var tenant = Guid.NewGuid();

        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenant))
        {
            var result = await OcrPageProcessor.ExtractAsync(ocr, images, 1, "test", CancellationToken.None);
            Assert.Equal(new[] { "First", "Second" }, result.Select(result => result.MarkdownText));
            await Assert.ThrowsAsync<OcrQuotaExceededException>(
                () => OcrPageProcessor.ExtractAsync(ocr, uncached, 2, "test", CancellationToken.None));
            Assert.Equal(1, fakeChat.Calls);
        }

        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenant))
        {
            var cached = await OcrPageProcessor.ExtractAsync(ocr, images, 1, "test", CancellationToken.None);
            Assert.Equal(2, cached.Count);
            var exceeded = await Assert.ThrowsAsync<OcrQuotaExceededException>(
                () => OcrPageProcessor.ExtractAsync(ocr, uncached, 1, "test", CancellationToken.None));
            Assert.Equal(new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero), exceeded.ResetAtUtc);
            Assert.Equal(1, fakeChat.Calls);
            clock.Now = clock.Now.AddMinutes(2);
            var nextDay = await OcrPageProcessor.ExtractAsync(ocr, uncached, 1, "test", CancellationToken.None);
            Assert.Equal("Next day", Assert.Single(nextDay).MarkdownText);
            Assert.Equal(2, fakeChat.Calls);
        }
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task VisionOcrRecoversAndFallsBackOnAmbiguousString()
    {
        var fakeChat = new CountingChatClient("{\"broken\":1\n{\"markdown\":\"Recovered OCR\",\"confidence\":0.91}", "{\"broken\":\"unfinished\n{\"markdown\":\"wrong\"}");
        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Gemini"; o.ChatModel = "gemini-3.8-flash"; });
        services.Configure<AuthOptions>(_ => { });
        services.AddSingleton<IChatClient>(fakeChat);
        services.AddSingleton<VisionLlmOcrService>();
        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();
        var bytes = Encoding.UTF8.GetBytes("fake-png");
        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid()))
        {
            var recovered = await ocr.ExtractMarkdownAsync(bytes, "image/png", "page", bypassCache: true);
            var fallback = await ocr.ExtractMarkdownAsync(bytes, "image/png", "page", bypassCache: true);
            Assert.Equal("Recovered OCR", recovered.MarkdownText);
            Assert.Contains("unfinished", fallback.MarkdownText);
        }
    }

    [Fact]
    public async Task VisionOcrRetriesInvalidResponseOnce()
    {
        var fakeChat = new CountingChatClient("not-json", """{"markdown":"retry ok","confidence":0.9}""");
        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Gemini"; o.ChatModel = "gemini-3.8-flash"; });
        services.Configure<AuthOptions>(_ => { });
        services.AddSingleton<IChatClient>(fakeChat);
        services.AddSingleton<VisionLlmOcrService>();
        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();
        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid()))
        {
            var result = await ocr.ExtractMarkdownAsync(Encoding.UTF8.GetBytes("fake-png"), "image/png", "page", bypassCache: true);
            Assert.Equal("retry ok", result.MarkdownText);
            Assert.Equal(2, fakeChat.Calls);
        }
    }

    [Fact]
    public async Task VisionOcrRetriesJsonMissingMarkdown()
    {
        var fakeChat = new CountingChatClient("""{"confidence":0.9}""", """{"markdown":"retry ok","confidence":0.9}""");
        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Gemini"; o.ChatModel = "gemini-3.8-flash"; });
        services.Configure<AuthOptions>(_ => { });
        services.AddSingleton<IChatClient>(fakeChat);
        services.AddSingleton<VisionLlmOcrService>();
        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();
        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid()))
        {
            var result = await ocr.ExtractMarkdownAsync(Encoding.UTF8.GetBytes("fake-png"), "image/png", "page", bypassCache: true);
            Assert.Equal("retry ok", result.MarkdownText);
            Assert.Equal(2, fakeChat.Calls);
        }
    }

    [Fact]
    public async Task VisionOcrRetryHonorsDailyQuota()
    {
        var fakeChat = new CountingChatClient("not-json", """{"markdown":"retry ok","confidence":0.9}""");
        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Gemini"; o.ChatModel = "gemini-3.8-flash"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o => o.MaxOcrPagesPerDay = 1);
        services.AddSingleton<IChatClient>(fakeChat);
        services.AddSingleton<VisionLlmOcrService>();
        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();
        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid()))
        {
            await Assert.ThrowsAsync<OcrQuotaExceededException>(() => ocr.ExtractMarkdownAsync(Encoding.UTF8.GetBytes("fake-png"), "image/png", "page", bypassCache: true));
            Assert.Equal(1, fakeChat.Calls);
        }
    }

    [Fact]
    public async Task VisionLlmOcrService_CachesByImageHash_AndBypassesWhenRequested()
    {
        var fakeChat = new CountingChatClient(
            """{"markdown":"Initial OCR text","confidence":0.91}""",
            """{"markdown":"Refreshed OCR text","confidence":0.98}""");

        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o =>
        {
            o.Provider = "Gemini";
            o.ChatModel = "gemini-3.8-flash";
        });
        services.Configure<AuthOptions>(_ => { });
        services.AddSingleton<IChatClient>(fakeChat);
        services.AddSingleton<VisionLlmOcrService>();

        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();
        var imgBytes = Encoding.UTF8.GetBytes("fake-png-bytes-page-1");

        var versions = await FixedPromptSource.FromSeed().ReadAsync(default);
        var template = new PromptTemplate("Alternate transcription policy");
        var alternate = versions["ocr.vision"] with { Version = 2, Template = template,
            Hash = template.ValidateAndHash("ocr.vision") };
        PromptSession Pin(params PromptVersion[] entries) => new(new FixedPromptSource(entries.ToFrozenDictionary(e => e.Task)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PromptSession>.Instance, "scripted", "local");
        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.Empty, prompts: Pin()))
            await Assert.ThrowsAsync<PromptUnavailableException>(() => ocr.ExtractMarkdownAsync(imgBytes, "image/png", "data"));
        Assert.Equal(0, fakeChat.Calls);

        // 1. First call for Tenant A: cache miss -> calls LLM
        var tenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenantA))
        {
            var first = await ocr.ExtractMarkdownAsync(imgBytes, "image/png", "doc.pdf Page 1", bypassCache: false);
            Assert.Equal("Initial OCR text", first.MarkdownText);
            Assert.Equal(1, fakeChat.Calls);

            // 2. Second call for Tenant A with same image: cache hit -> does NOT call LLM
            var second = await ocr.ExtractMarkdownAsync(imgBytes, "image/png", "doc2.pdf Page 1", bypassCache: false);
            Assert.Equal("Initial OCR text", second.MarkdownText);
            Assert.Equal(1, fakeChat.Calls);
        }

        // 3. Tenant B with the SAME image: must NOT hit Tenant A's cache
        var tenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenantB))
        {
            var tenantBResult = await ocr.ExtractMarkdownAsync(imgBytes, "image/png", "doc-b.pdf Page 1", bypassCache: false);
            Assert.Equal("Refreshed OCR text", tenantBResult.MarkdownText);
            Assert.Equal(2, fakeChat.Calls);
        }

        // 4. Re-OCR for Tenant A with bypassCache: true -> calls LLM again & updates Tenant A cache
        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenantA))
        {
            var third = await ocr.ExtractMarkdownAsync(imgBytes, "image/png", "doc.pdf Page 1", bypassCache: true);
            Assert.Equal("Refreshed OCR text", third.MarkdownText);
            Assert.Equal(0.98, third.Confidence);
            Assert.Equal(3, fakeChat.Calls);
        }
        var calls = fakeChat.Calls;
        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenantA, prompts: Pin(alternate)))
        {
            await ocr.ExtractMarkdownAsync(imgBytes, "image/png", "CANARY_712");
            Assert.Equal(calls + 1, fakeChat.Calls);
            Assert.Equal(template.Body, fakeChat.Policy);
            await ocr.ExtractMarkdownAsync(imgBytes, "image/png", "second");
            Assert.Equal(calls + 1, fakeChat.Calls);
        }
    }

    [Fact]
    public async Task ReOcrPageAsync_ReplacesOnlyTargetPageChunks_AndCleansUpOnDelete()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"docmind-ocr-test-{Guid.NewGuid():N}");
        try
        {
            var fakeChat = new CountingChatClient(
                """{"markdown":"Initial scanned page content","confidence":0.60}""",
                """{"markdown":"Improved scanned page content with high clarity","confidence":0.95}""");

            using var testDb = TestPostgresDatabase.Create();
            var services = new ServiceCollection();
            services.AddScoped<MutableTenantContext>();
            services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
            services.AddScoped(_ => PromptBaselineTests.Session());
            services.AddSingleton(TimeProvider.System);
            TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
            services.Configure<AiOptions>(o =>
            {
                o.Provider = "Gemini";
                o.ChatModel = "gemini-3.8-flash";
            });
            services.Configure<OcrStorageOptions>(o => o.PageStorePath = tempDir);
            services.AddSingleton<IOcrPageStorage, FileSystemOcrPageStorage>();
            services.AddSingleton<IChatClient>(fakeChat);
            services.AddSingleton<IOcrService, VisionLlmOcrService>();
            services.AddSingleton<IDocumentParser, ImageDocumentParser>();
            services.AddSingleton<ITextChunker, RecursiveTextChunker>();
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new MockEmbeddingGenerator(1536));
            services.AddSingleton(new IngestionQueue(16));
            services.AddScoped<DocumentIngestionService>();

            await using var sp = services.BuildServiceProvider();
            using var scope = sp.CreateScope();
            scope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(
                new TestTenantContext().TenantId, null, "Admin", true);
            var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
            var pageStorage = scope.ServiceProvider.GetRequiredService<IOcrPageStorage>();
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();

            await using var imgStream = new MemoryStream(Encoding.UTF8.GetBytes("scanned-invoice-page-bytes"));
            var outcome = await ingestion.IngestAsync(imgStream, "invoice.png", "image/png", 26);

            Assert.False(outcome.Deduplicated);
            var storedPages = await pageStorage.ListStoredPageNumbersAsync(outcome.Document.Id);
            Assert.Equal([1], storedPages);

            var initialChunks = await store.ListChunksByDocumentAsync(outcome.Document.Id);
            Assert.Single(initialChunks);
            Assert.True(initialChunks[0].NeedsReview);
            Assert.Contains("Initial scanned page content", initialChunks[0].Content);

            var reOcr = await ingestion.ReOcrPageAsync(outcome.Document.Id, 1);
            Assert.NotNull(reOcr);
            Assert.False(reOcr!.NeedsReview);
            Assert.Equal(0.95, reOcr.Confidence);

            var updatedChunks = await store.ListChunksByDocumentAsync(outcome.Document.Id);
            Assert.Single(updatedChunks);
            Assert.False(updatedChunks[0].NeedsReview);
            Assert.Contains("Improved scanned page content", updatedChunks[0].Content);

            await pageStorage.DeleteDocumentPagesAsync(outcome.Document.Id);
            Assert.Empty(await pageStorage.ListStoredPageNumbersAsync(outcome.Document.Id));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [PostgresFact]
    public async Task VisionLlmOcrService_BisectsFailedMultiImageBatch_AndRecoversAllRegions()
    {
        var recordedBatchSizes = new List<int>();
        var scripted = new BatchAwareChatClient(messages =>
        {
            var imgCount = messages[1].Contents.OfType<DataContent>().Count();
            recordedBatchSizes.Add(imgCount);
            if (imgCount == 4)
                return """[{"image":1,"markdown":"Incomplete batch"}]""";
            if (imgCount == 2 && recordedBatchSizes.Count(s => s == 2) == 1)
                return """[{"image":1,"markdown":"Region 1","confidence":0.92},{"image":2,"markdown":"Region 2","confidence":0.91}]""";
            if (imgCount == 2)
                return "Malformed non-array output for 2 images";
            var singleCallIndex = recordedBatchSizes.Count(s => s == 1);
            return singleCallIndex == 1
                ? """{"markdown":"Region 3","confidence":0.88}"""
                : "Region 4 unstructured fallback";
        });

        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Ollama"; o.ChatModel = "docmind-benchmark-vision:latest"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o => { o.MaxOcrPagesPerDay = 20; o.MaxOcrPagesPerFile = 10; });
        services.AddSingleton<IChatClient>(scripted);
        services.AddSingleton<VisionLlmOcrService>();

        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();
        var images = Enumerable.Range(1, 4)
            .Select(i => new OcrPageImageData([(byte)(10 + i)], "image/png"))
            .ToArray();

        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid()))
        {
            var results = await OcrPageProcessor.ExtractAsync(ocr, images, 3, "turing-p3", CancellationToken.None);
            Assert.Equal(4, results.Count);
            Assert.Equal("Region 1", results[0].MarkdownText);
            Assert.Equal("Region 2", results[1].MarkdownText);
            Assert.Equal("Region 3", results[2].MarkdownText);
            Assert.Contains("Region 4 unstructured fallback", results[3].MarkdownText);
            Assert.Equal([4, 2, 2, 1, 1, 1], recordedBatchSizes);
        }
    }

    [PostgresFact]
    public async Task VisionLlmOcrService_RecoversFromSdkArgumentOutOfRangeException_ViaBisectAndRetry()
    {
        var recordedBatchSizes = new List<int>();
        var scripted = new BatchAwareChatClient(messages =>
        {
            var imgCount = messages[1].Contents.OfType<DataContent>().Count();
            recordedBatchSizes.Add(imgCount);
            if (imgCount > 1)
                throw new ArgumentOutOfRangeException("index");
            return recordedBatchSizes.Count(s => s == 1) == 1
                ? """{"markdown":"Recovered single A","confidence":0.91}"""
                : """{"markdown":"Recovered single B","confidence":0.89}""";
        });

        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Ollama"; o.ChatModel = "docmind-benchmark-vision:latest"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o => { o.MaxOcrPagesPerDay = 20; o.MaxOcrPagesPerFile = 10; });
        services.AddSingleton<IChatClient>(scripted);
        services.AddSingleton<VisionLlmOcrService>();

        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();
        var images = new[]
        {
            new OcrPageImageData([21], "image/png"),
            new OcrPageImageData([22], "image/png")
        };

        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid()))
        {
            var results = await OcrPageProcessor.ExtractAsync(ocr, images, 7, "turing-p7", CancellationToken.None);
            Assert.Equal(["Recovered single A", "Recovered single B"], results.Select(r => r.MarkdownText));
            Assert.Equal([2, 1, 1], recordedBatchSizes);
        }
    }

    [PostgresFact]
    public async Task VisionLlmOcrService_RecoversWhenSingleRegionReturnsJsonObjectWithoutMarkdown()
    {
        var scripted = new BatchAwareChatClient(_ =>
            "Here is the code block:\n{ \"status\": \"ok\", \"goto\": \"L1\" }\nActual line of OCR text.");

        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Ollama"; o.ChatModel = "docmind-benchmark-vision:latest"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o => { o.MaxOcrPagesPerDay = 20; o.MaxOcrPagesPerFile = 10; });
        services.AddSingleton<IChatClient>(scripted);
        services.AddSingleton<VisionLlmOcrService>();

        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();

        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid()))
        {
            var result = await ocr.ExtractMarkdownAsync([31], "image/png", "ewd-p3", bypassCache: true);
            Assert.Contains("Actual line of OCR text.", result.MarkdownText);
        }
    }

    [PostgresFact]
    public async Task VisionLlmOcrService_StripsVlmConversationalFluff_AndDiscardsPunctuationSpecks()
    {
        var replies = new Queue<string>(
        [
            """{"markdown":"Markdown:\n# Newsletter","confidence":0.94}""",
            """{"markdown":"- **cleaned markdown**\nSure, here is the clean Markdown version of your request:\nActual paragraph text.","confidence":0.92}""",
            """{"markdown":"Please note that all the images provided are completely unreadable. I have reformatted the text.","confidence":0.85}""",
            "..::..",
            "..::.."
        ]);
        var scripted = new BatchAwareChatClient(_ => replies.Dequeue());

        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Ollama"; o.ChatModel = "docmind-benchmark-vision:latest"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o => { o.MaxOcrPagesPerDay = 20; o.MaxOcrPagesPerFile = 10; });
        services.AddSingleton<IChatClient>(scripted);
        services.AddSingleton<VisionLlmOcrService>();

        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();

        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid()))
        {
            var h = await ocr.ExtractMarkdownAsync([41], "image/png", "nl-p1-1", bypassCache: true);
            var p = await ocr.ExtractMarkdownAsync([42], "image/png", "nl-p1-2", bypassCache: true);
            var u = await ocr.ExtractMarkdownAsync([43], "image/png", "nl-p1-3", bypassCache: true);
            var s = await ocr.ExtractMarkdownAsync([44], "image/png", "nl-p1-4", bypassCache: true);

            Assert.Equal("# Newsletter", h.MarkdownText);
            Assert.Equal("Actual paragraph text.", p.MarkdownText);
            Assert.Equal(string.Empty, u.MarkdownText);
            Assert.Equal(string.Empty, s.MarkdownText);
        }
    }

    [PostgresFact]
    public async Task VisionLlmOcrService_RetriesRateLimitWithoutBisectingBatch()
    {
        var recordedBatchSizes = new List<int>();
        var timer = new InstantTimerProvider();
        var calls = 0;
        var scripted = new BatchAwareChatClient(messages =>
        {
            var imgCount = messages[1].Contents.OfType<DataContent>().Count();
            recordedBatchSizes.Add(imgCount);
            calls++;
            if (calls <= 2)
                throw new HttpRequestException("Gemini RPM limit", null, HttpStatusCode.TooManyRequests);
            if (calls == 3)
                throw new HttpRequestException("Gemini overloaded", null, HttpStatusCode.ServiceUnavailable);
            return """[{"image":1,"markdown":"R1","confidence":0.95},{"image":2,"markdown":"R2","confidence":0.94},{"image":3,"markdown":"R3","confidence":0.93},{"image":4,"markdown":"R4","confidence":0.92}]""";
        });

        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton<TimeProvider>(timer);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Gemini"; o.ChatModel = "gemini-3.5-flash-lite"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o => { o.MaxOcrPagesPerDay = 20; o.MaxOcrPagesPerFile = 10; o.MaxOcrCallsPerDay = 50; });
        services.AddSingleton<IChatClient>(scripted);
        services.AddSingleton<VisionLlmOcrService>();

        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();
        var images = Enumerable.Range(1, 4)
            .Select(i => new OcrPageImageData([(byte)(50 + i)], "image/png"))
            .ToArray();

        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid()))
        {
            var results = await OcrPageProcessor.ExtractAsync(ocr, images, 1, "rate-limit-p1", CancellationToken.None);
            Assert.Equal(4, results.Count);
            Assert.Equal(["R1", "R2", "R3", "R4"], results.Select(r => r.MarkdownText));
            Assert.Equal([4, 4, 4, 4], recordedBatchSizes);
            Assert.Equal(3, timer.Delays.Count);
            Assert.All(timer.Delays, d => Assert.True(d >= TimeSpan.FromSeconds(2), $"Expected backoff >= 2s, got {d}"));
        }
    }

    private sealed class InstantTimerProvider : TimeProvider
    {
        public List<TimeSpan> Delays { get; } = [];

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

    private sealed class BatchAwareChatClient(Func<ChatMessage[], string> respond) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, respond(messages.ToArray()))));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class TestTenantContext : ITenantContext
    {
        public Guid TenantId => Guid.Parse("11111111-1111-1111-1111-111111111111");
        public Guid? AccountId => null;
        public string Role => "Admin";
        public bool IsAdmin => true;
        public bool IsAuthenticated => true;
    }

    private sealed class CountingChatClient(params string[] responses) : IChatClient
    {
        public string? Policy { get; private set; }
        private int _index;
        public int Calls => _index;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var frames = messages.ToArray();
            Assert.Equal(new[] { ChatRole.System, ChatRole.User }, frames.Select(m => m.Role));
            Assert.All(frames[0].Contents, c => Assert.IsType<TextContent>(c));
            Assert.NotEmpty(frames[1].Contents.OfType<DataContent>());
            Policy = frames[0].Text;
            var text = responses[Math.Min(_index, responses.Length - 1)];
            _index++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [PostgresFact]
    public async Task OcrCacheStore_ConcurrentSetSameKey_DoesNotThrowUniqueViolation()
    {
        using var testDb = TestPostgresDatabase.Create();
        var tenantId = Guid.NewGuid();
        var services = new ServiceCollection();
        services.AddScoped<ITenantContext>(_ =>
        {
            var ctx = new MutableTenantContext();
            ctx.Set(tenantId, null, "Admin", true);
            return ctx;
        });
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        await using var provider = services.BuildServiceProvider();

        using var barrier = new Barrier(8);
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            using var scope = provider.CreateScope();
            var cache = scope.ServiceProvider.GetRequiredService<IOcrCacheStore>();
            barrier.SignalAndWait();
            await cache.SetAsync(new OcrCacheEntry
            {
                TenantId = tenantId,
                ImageHash = "shared-logo-hash",
                Provider = "OpenAI",
                Model = "gpt-4o",
                MarkdownText = $"# Logo {i}",
                Confidence = 0.99
            }, CancellationToken.None);
        })).ToArray();

        await Task.WhenAll(tasks);

        using var verifyScope = provider.CreateScope();
        var store = verifyScope.ServiceProvider.GetRequiredService<IOcrCacheStore>();
        var saved = await store.GetAsync(tenantId, "shared-logo-hash", "OpenAI", "gpt-4o", CancellationToken.None);
        Assert.NotNull(saved);
    }

    [PostgresFact]
    public async Task EmbeddingCache_ConflictDoesNotPoisonCallerChangeTracker()
    {
        using var testDb = TestPostgresDatabase.Create();
        var tenantId = Guid.NewGuid();
        var services = new ServiceCollection();
        services.AddScoped<ITenantContext>(_ =>
        {
            var ctx = new MutableTenantContext();
            ctx.Set(tenantId, null, "Admin", true);
            return ctx;
        });
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        await using var provider = services.BuildServiceProvider();

        var now = DateTimeOffset.UtcNow;
        var vec = Enumerable.Repeat(0.1f, 1536).ToArray();

        using (var seedScope = provider.CreateScope())
        {
            var embedCache = seedScope.ServiceProvider.GetRequiredService<IEmbeddingCacheStore>();
            await embedCache.SetManyAsync(tenantId,
            [
                new EmbeddingCacheEntry
                {
                    TenantId = tenantId,
                    TextHash = "dup-hash",
                    Provider = "OpenAI",
                    Model = "text-embedding-3-small",
                    Dimensions = 1536,
                    Embedding = vec,
                    CreatedAtUtc = now,
                    LastAccessedAtUtc = now
                }
            ], CancellationToken.None);
        }

        using var callerScope = provider.CreateScope();
        var db = callerScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var embedStore = callerScope.ServiceProvider.GetRequiredService<IEmbeddingCacheStore>();

        // Stage an unrelated entity in ChangeTracker before calling SetManyAsync
        var nb = new Notebook { Id = Guid.NewGuid(), TenantId = tenantId, Title = "Caller Notebook" };
        db.Notebooks.Add(nb);

        // Concurrent/duplicate insert should upsert cleanly without poisoning db.ChangeTracker
        await embedStore.SetManyAsync(tenantId,
        [
            new EmbeddingCacheEntry
            {
                TenantId = tenantId,
                TextHash = "dup-hash",
                Provider = "OpenAI",
                Model = "text-embedding-3-small",
                Dimensions = 1536,
                Embedding = vec,
                CreatedAtUtc = now,
                LastAccessedAtUtc = now
            }
        ], CancellationToken.None);

        await db.SaveChangesAsync();
        Assert.NotNull(await db.Notebooks.FindAsync(nb.Id));
    }
}
