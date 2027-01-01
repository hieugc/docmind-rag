using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Ocr;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace DocMind.IntegrationTests;

public sealed class LayoutDecoupledPdfParserTests
{
    [Fact]
    public async Task Stage3Manifest_TracksEffectiveOcrModelAndProvider()
    {
        var settings = new LiveOcrSettings();
        var parser = new LayoutDecoupledPdfParser(new StubDetector(_ => []), new RecordingBatchOcrService(),
            new StubRenderer(0), new ReadyPdfEngine(), new NoOpOcrPageStorage(), Options.Create(new IngestionOptions()),
            settingsProvider: settings);
        var first = await parser.ComputeStage3ConfigHashAsync(null);
        settings.Value = settings.Value with { OcrModel = "other" };
        var second = await parser.ComputeStage3ConfigHashAsync(null);
        Assert.NotEqual(first, second);
        settings.Value = settings.Value with { OcrProvider = "another" };
        Assert.NotEqual(second, await parser.ComputeStage3ConfigHashAsync(null));
    }

    private sealed class LiveOcrSettings : ISystemSettingsProvider
    {
        public EffectiveOcrSettings Value { get; set; } = new(2000, 15, 0.25, 10, 6, 500, 0.75, 45, 1, 20, 150, 20, 4194304);
        public ValueTask<EffectiveOcrSettings> GetCurrentAsync(CancellationToken ct = default) => ValueTask.FromResult(Value);
        public Task<SystemSettingsSnapshot> GetSnapshotAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SystemSettingsSnapshot> UpdateAsync(SystemSettingsPatch patch, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SystemSettingsSnapshot> ResetToDefaultsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public void Invalidate() { }
    }

    [PostgresFact]
    public async Task SupersededAmount_UsesIsolatedReadAndReusesVerifiedCacheOnly()
    {
        using var db = TestPostgresDatabase.Create();
        var primary = new SequentialJsonChatClient(
            """{"markdown":"~~1.850.000.000 VND~~ SUPERSEDED","confidence":0.95}""",
            """{"markdown":"~~1.850.000.000 VND~~ ĐÃ HỦY BỎ","confidence":0.86}""",
            """{"markdown":"~~1.950.000.000 VND~~ SUPERSEDED","confidence":0.99}""",
            """{"markdown":"~~1.850.000.000 VND~~ SUPERSEDED","confidence":0.97}""");
        await using var provider = AmountServices(db.ConnectionString, primary);
        var ocr = provider.GetRequiredService<VisionLlmOcrService>();
        var tenant = Guid.NewGuid();
        using var document = OcrIngestionScope.Begin(Guid.NewGuid(), tenant, prompts: PromptBaselineTests.Session());
        using var page = OcrIngestionScope.BeginPage(1);
        OcrIngestionScope.MarkLayoutPipeline();
        var image = new OcrPageImageData([17], "image/png", new DocumentSourceMeta(Page: 1, RegionType: "figure"));
        var first = Assert.Single(await ocr.ExtractPageAsync([image], "invoice", false));
        Assert.Equal(2, primary.Calls);
        Assert.False(OcrPageProcessor.ToSegment(first, image, 1)!.NeedsReview);
        var hit = Assert.Single(await ocr.ExtractPageAsync([image], "invoice", false));
        Assert.True(hit.CacheHit);
        Assert.Equal(2, primary.Calls);
        Assert.Equal(first.MarkdownText, hit.MarkdownText);
        Assert.False(OcrPageProcessor.ToSegment(hit, image, 1)!.NeedsReview);

        // A different verifier must not inherit the previous policy's approval.
        var reread = new SequentialJsonChatClient("""{"markdown":"SUPERSEDED 1,850,000,000 VND","confidence":0.98}""");
        var verifier = new SequentialJsonChatClient("""{"markdown":"~~1.850.000.000 VND~~ ĐÃ HỦY BỎ","confidence":0.84}""");
        await using var changed = AmountServices(db.ConnectionString, reread, verifier);
        var next = changed.GetRequiredService<VisionLlmOcrService>();
        var verified = Assert.Single(await next.ExtractPageAsync([image], "invoice", false));
        Assert.False(verified.CacheHit);
        Assert.False(OcrPageProcessor.ToSegment(verified, image, 1)!.NeedsReview);
        Assert.True(Assert.Single(await next.ExtractPageAsync([image], "invoice", false)).CacheHit);
        Assert.Equal(1, reread.Calls);
        Assert.Equal(1, verifier.Calls);

        // Legacy cache entry with the same region key, before verification was introduced.
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(tenant, null, "System", true);
        var cache = scope.ServiceProvider.GetRequiredService<IOcrCacheStore>();
        var prompt = await OcrIngestionScope.Prompts!.PinAsync("ocr.vision.figure", CancellationToken.None);
        var prefix = Encoding.UTF8.GetBytes($"ocr.vision.figure:{prompt.Version}:{prompt.Hash}:image/png:figure:");
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(prefix.Concat(image.Bytes).ToArray()));
        var entry = (await cache.GetAsync(tenant, hash, "Gemini", "gemini-test"))!;
        Assert.NotNull(entry);
        await cache.SetAsync(new DocMind.Domain.Entities.OcrCacheEntry
        {
            TenantId = tenant, Provider = entry.Provider, Model = entry.Model, ImageHash = hash,
            MarkdownText = "~~1.950.000.000 VND~~ SUPERSEDED", Confidence = 0.95
        });
        var legacy = Assert.Single(await ocr.ExtractPageAsync([image], "invoice", false));
        Assert.Equal(4, primary.Calls);
        var disputed = OcrPageProcessor.ToSegment(legacy, image, 1)!;
        Assert.True(disputed.NeedsReview);
        Assert.DoesNotContain("1.950", disputed.Text);
        Assert.DoesNotContain("1.850", disputed.Text);
    }

    [PostgresFact]
    public async Task SupersededAmount_ConflictsAndExhaustedCapsStayFlaggedInStage3AndBatches()
    {
        using var db = TestPostgresDatabase.Create();
        var primary = new SequentialJsonChatClient(
            """[{"image":1,"markdown":"~~1.950.000.000 VND~~ SUPERSEDED","confidence":0.95},{"image":2,"markdown":"ĐÃ HỦY BỎ 2.850.000.000 VND","confidence":0.96}]""",
            """{"markdown":"SUPERSEDED 3.850.000.000 VND","confidence":0.98}""");
        var secondary = new SequentialJsonChatClient("""{"markdown":"~~1.850.000.000 VND~~ SUPERSEDED","confidence":0.99}""");
        await using var provider = AmountServices(db.ConnectionString, primary, secondary, cap: 1);
        var ocr = provider.GetRequiredService<VisionLlmOcrService>();
        using var document = OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid(), prompts: PromptBaselineTests.Session());
        var parser = new LayoutDecoupledPdfParser(
            new StubDetector(_ => [new LayoutRegion("figure", 10, 10, 180, 70), new LayoutRegion("figure", 10, 90, 180, 155)]),
            ocr, new StubRenderer(0), new ReadyPdfEngine(), new NoOpOcrPageStorage(), Options.Create(new IngestionOptions()));
        var segments = await parser.ParseAsync(new MemoryStream(CreateSinglePagePdf()), "prices.pdf");
        Assert.Equal(1, secondary.Calls);
        Assert.Equal(2, segments.Count);
        Assert.All(segments, s =>
        {
            Assert.True(s.NeedsReview);
            Assert.Contains("cần xác minh", s.Text);
            Assert.DoesNotContain(".000.000", s.Text);
        });
        var image = new OcrPageImageData([12], "image/png", new DocumentSourceMeta(Page: 2, RegionType: "figure"));
        var tel = new OcrBatchTelemetry(1);
        using var batch = OcrIngestionScope.BeginBatchTelemetry(tel);
        var result = Assert.Single(await OcrPageProcessor.ExtractAsync(ocr, [image], 2, "next", CancellationToken.None));
        Assert.True(OcrPageProcessor.ToSegment(result, image, 2)!.NeedsReview);
        Assert.NotNull(tel.Regions[0]!.ValidationWarning);
        Assert.Equal(1, secondary.Calls);
    }

    [PostgresFact]
    public async Task SupersededAmount_MalformedVerificationRefusalAndQuotaCannotClearReview()
    {
        using var db = TestPostgresDatabase.Create();
        var primary = new SequentialJsonChatClient("""{"markdown":"~~1.850.000.000 VND~~ SUPERSEDED","confidence":0.99}""");
        var secondary = new SequentialJsonChatClient("not-json", """{"markdown":"Sorry, I cannot transcribe this blurry region.","confidence":0.98}""");
        await using var provider = AmountServices(db.ConnectionString, primary, secondary);
        var limits = provider.GetRequiredService<IOptions<IngestionOptions>>().Value;
        limits.MaxOcrPagesPerDay = 5;
        limits.MaxOcrCallsPerDay = 5;
        using var document = OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid(), prompts: PromptBaselineTests.Session());
        OcrIngestionScope.MarkLayoutPipeline();
        var ocr = provider.GetRequiredService<VisionLlmOcrService>();
        // Two pairs of calls, then only the primary fits in the daily budget.
        for (byte i = 1; i <= 3; i++)
        {
            var image = new OcrPageImageData([i], "image/png", new DocumentSourceMeta(Page: i, RegionType: "figure"));
            var result = Assert.Single(await OcrPageProcessor.ExtractAsync(ocr, [image], i, "prices", CancellationToken.None));
            Assert.Equal(i == 3 ? "AmountVerificationQuota" : "AmountVerificationUnavailable", result.ValidationWarning);
            var segment = OcrPageProcessor.ToSegment(result, image, i)!;
            Assert.True(segment.NeedsReview);
            Assert.DoesNotContain("1.850", segment.Text);
        }
        Assert.Equal(3, primary.Calls);
        Assert.Equal(2, secondary.Calls);
    }

    [PostgresFact]
    public async Task SupersededAmount_CancellationDuringVerificationStopsPublication()
    {
        using var db = TestPostgresDatabase.Create();
        using var cancel = new CancellationTokenSource();
        const string response = """{"markdown":"~~1.850.000.000 VND~~ SUPERSEDED","confidence":0.96}""";
        var primary = new SequentialJsonChatClient(response);
        var secondary = new SequentialJsonChatClient(response) { OnCall = cancel.Cancel };
        await using var provider = AmountServices(db.ConnectionString, primary, secondary);
        using var document = OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid(), prompts: PromptBaselineTests.Session());
        var ocr = provider.GetRequiredService<VisionLlmOcrService>();
        var image = new OcrPageImageData([44], "image/png", new DocumentSourceMeta(Page: 1, RegionType: "figure"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OcrPageProcessor.ExtractAsync(ocr, [image], 1, "prices", cancel.Token));
        Assert.Equal(1, secondary.Calls);
        Assert.Equal(1, primary.Calls);
    }

    private static ServiceProvider AmountServices(string connectionString, IChatClient chat, IChatClient? secondary = null, int cap = 3)
    {
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, connectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Gemini"; o.ChatModel = "gemini-test"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o =>
        {
            o.MaxOcrEscalationsPerPage = cap;
            o.MaxOcrEscalationsPerDocument = cap;
        });
        services.AddSingleton(chat);
        if (secondary is not null)
            services.AddSingleton<IOcrEscalationResolver>(new StubEscalationResolver(secondary, "OpenAI", "verification-test"));
        services.AddSingleton<VisionLlmOcrService>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task ParsesRegionsWithBoundedBatchesNoiseFilteringDeduplicationBboxMappingAndPageOrder()
    {
        var page1Regions = Enumerable.Range(0, 13)
            .Select(i => new LayoutRegion("plain_text", 10 + i * 12, 10, 20 + i * 12, 30, 0.95))
            .Concat([
                new LayoutRegion("abandon", 0, 0, 20, 20, 0.99),
                new LayoutRegion("header", 0, 0, 200, 10, 0.98),
                new LayoutRegion("footer", 0, 190, 200, 200, 0.97),
                new LayoutRegion("plain_text", 10, 10, 20, 30, 0.95) // Exact duplicate of region 0
            ])
            .ToArray();
        var page2Regions = new[] { new LayoutRegion("figure", 50, 40, 150, 100, 0.96) };
        var page3Regions = new[] { new LayoutRegion("table", 20, 20, 180, 80, 0.94) };

        var renderer = new StubRenderer(delayPageOneMs: 60);
        var detector = new StubDetector(page => page switch
        {
            1 => page1Regions,
            2 => page2Regions,
            3 => page3Regions,
            _ => []
        });
        var ocr = new RecordingBatchOcrService();
        var parser = new LayoutDecoupledPdfParser(
            detector,
            ocr,
            renderer,
            new ReadyPdfEngine(),
            new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions { MaxRegionsPerBatch = 6, RegionCropPaddingPx = 10, MaxOcrParallelism = 3 }));

        var pdfBytes = CreateThreePagePdf();
        await using var stream = new MemoryStream(pdfBytes);
        var segments = await parser.ParseAsync(stream, "phase1-fixture.pdf");

        Assert.Equal(15, segments.Count);
        Assert.Equal(Enumerable.Repeat(1, 13).Concat([2, 3]), segments.Select(s => s.PageNumber!.Value));
        Assert.DoesNotContain(segments, s => s.SourceMeta?.RegionType is "abandon" or "header" or "footer");

        var page1Batches = ocr.Batches.Where(b => b.ContextHint.Contains("page 1", StringComparison.Ordinal)).Select(b => b.Count).ToArray();
        Assert.Equal([6, 6, 1], page1Batches);
        Assert.All(ocr.Batches, b => Assert.InRange(b.Count, 1, 6));

        var figure = Assert.Single(segments, s => s.PageNumber == 2);
        Assert.Equal("figure", figure.SourceMeta?.RegionType);
        Assert.Equal(1, figure.SourceMeta?.FigureIndex);
        Assert.Equal("LayoutDecoupledVision", figure.SourceMeta?.ExtractionMethod);
        // 200x200 image on /MediaBox [0 0 400 400], region (50, 40, 150, 100) -> [100, 200, 300, 320]
        Assert.Equal([100d, 200d, 300d, 320d], figure.SourceMeta?.Bbox);

        var table = Assert.Single(segments, s => s.PageNumber == 3);
        Assert.Equal("table", table.SourceMeta?.RegionType);
        Assert.Equal(1, table.SourceMeta?.FigureIndex);
        // 200x200 image on /CropBox [100 50 350 300] (width 250, height 250), region (20, 20, 180, 80) -> [125, 200, 325, 275]
        Assert.Equal([125d, 200d, 325d, 275d], table.SourceMeta?.Bbox);
    }

    [Fact]
    public async Task V4Review_DeduplicatesIdenticalOrHighOverlapBoxesAcrossConfidenceLevels()
    {
        var page1Regions = new[]
        {
            new LayoutRegion("title", 20, 10, 180, 30, 0.98),
            new LayoutRegion("title", 22, 10, 178, 30, 0.72), // High IoU duplicate with lower confidence
            new LayoutRegion("figure", 20, 50, 180, 120, 0.96),
            new LayoutRegion("figure", 20, 50, 180, 120, 0.69) // Exact same bbox, different confidence
        };

        var renderer = new StubRenderer(delayPageOneMs: 0);
        var detector = new StubDetector(page => page == 1 ? page1Regions : []);
        var ocr = new RecordingBatchOcrService();
        var parser = new LayoutDecoupledPdfParser(
            detector, ocr, renderer, new ReadyPdfEngine(), new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions { MaxRegionsPerBatch = 6, RegionCropPaddingPx = 4, MaxOcrParallelism = 1 }));

        await using var stream = new MemoryStream(CreateThreePagePdf());
        var segments = await parser.ParseAsync(stream, "edge-v4-03-dedup.pdf");

        Assert.Equal(2, segments.Count);
        Assert.Equal(1, segments.Count(s => s.SourceMeta?.RegionType == "title"));
        Assert.Equal(1, segments.Count(s => s.SourceMeta?.RegionType == "figure"));
    }

    [Fact]
    public async Task VisionOcrCacheKeyDiscriminatesBytesRegionTypeAndPromptVersion()
    {
        var chat = new SequentialJsonChatClient(
            """{"markdown":"First plain text","confidence":0.95}""",
            """{"markdown":"Changed region bytes","confidence":0.95}""",
            """{"markdown":"<table><tr><td>Table</td></tr></table>","confidence":0.95}""",
            """{"markdown":"Updated prompt v2","confidence":0.95}""");

        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Gemini"; o.ChatModel = "gemini-test"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o => { o.MaxOcrPagesPerDay = 20; o.MaxOcrPagesPerFile = 20; });
        services.AddSingleton<IChatClient>(chat);
        services.AddSingleton<VisionLlmOcrService>();
        await using var provider = services.BuildServiceProvider();

        var ocr = provider.GetRequiredService<VisionLlmOcrService>();
        var renderer = new StubRenderer(delayPageOneMs: 0);
        var regionType = "plain_text";
        var regionBox = new LayoutRegion(regionType, 20, 20, 100, 80, 0.95);
        var detector = new StubDetector(_ => [regionBox with { RegionType = regionType }]);
        var parser = new LayoutDecoupledPdfParser(
            detector,
            ocr,
            renderer,
            new ReadyPdfEngine(),
            new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions { RegionCropPaddingPx = 0 }));

        var pdfBytes = CreateSinglePagePdf();
        var promptSource = new MutablePromptSource(CreateVisionPrompt(version: 1, "Extract markdown v1."));

        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid(), prompts: new PromptSession(promptSource, NullLogger<PromptSession>.Instance, "Gemini", "gemini-test")))
        {
            var first = await parser.ParseAsync(new MemoryStream(pdfBytes), "cache.pdf");
            Assert.Equal("First plain text", Assert.Single(first).Text);
            Assert.Equal(1, chat.Calls);

            // Identical bytes + regionType + promptVersion => cache hit
            var hit = await parser.ParseAsync(new MemoryStream(pdfBytes), "cache.pdf");
            Assert.Equal("First plain text", Assert.Single(hit).Text);
            Assert.Equal(1, chat.Calls);

            // Different bytes (renderer draws a different pixel) + same regionType + same promptVersion => cache miss
            renderer.PixelSeed = 2;
            var diffBytes = await parser.ParseAsync(new MemoryStream(pdfBytes), "cache.pdf");
            Assert.Equal("Changed region bytes", Assert.Single(diffBytes).Text);
            Assert.Equal(2, chat.Calls);

            // Same bytes + different regionType => cache miss
            regionType = "table";
            var diffType = await parser.ParseAsync(new MemoryStream(pdfBytes), "cache.pdf");
            Assert.Contains("Table", Assert.Single(diffType).Text);
            Assert.Equal(3, chat.Calls);
        }

        // Same bytes + same regionType ("table") + different promptVersion => cache miss
        promptSource.Current = CreateVisionPrompt(version: 2, "Extract markdown v2.");
        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid(), prompts: new PromptSession(promptSource, NullLogger<PromptSession>.Instance, "Gemini", "gemini-test")))
        {
            var diffPrompt = await parser.ParseAsync(new MemoryStream(pdfBytes), "cache.pdf");
            Assert.Equal("Updated prompt v2", Assert.Single(diffPrompt).Text);
            Assert.Equal(4, chat.Calls);
        }
    }

    [Fact]
    public async Task RegionPromptTasks_PinPerRegionPromptAndSeparateCache()
    {
        var seed = await FixedPromptSource.FromSeed().ReadAsync(default);
        Assert.True(seed.ContainsKey("ocr.vision.text"));
        Assert.True(seed.ContainsKey("ocr.vision.table"));
        Assert.True(seed.ContainsKey("ocr.vision.formula"));
        Assert.True(seed.ContainsKey("ocr.vision.figure"));

        var seenSystemPrompts = new List<string>();
        var chat = new CapturingJsonChatClient(seenSystemPrompts,
            """{"markdown":"<table><tr><td>10</td></tr></table>","confidence":0.95}""",
            """{"markdown":"Figure description","confidence":0.95}""",
            """{"markdown":"<table><tr><td>20</td></tr></table>","confidence":0.95}""");

        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Gemini"; o.ChatModel = "gemini-test"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o => { o.MaxOcrPagesPerDay = 20; o.MaxOcrPagesPerFile = 20; });
        services.AddSingleton<IChatClient>(chat);
        services.AddSingleton<VisionLlmOcrService>();
        await using var provider = services.BuildServiceProvider();

        var ocr = provider.GetRequiredService<VisionLlmOcrService>();
        var renderer = new StubRenderer(delayPageOneMs: 0);
        var activeType = "table";
        var detector = new StubDetector(_ => [new LayoutRegion(activeType, 20, 20, 100, 80, 0.95)]);
        var parser = new LayoutDecoupledPdfParser(detector, ocr, renderer, new ReadyPdfEngine(),
            new NoOpOcrPageStorage(), Options.Create(new IngestionOptions { RegionCropPaddingPx = 0 }));
        var pdfBytes = CreateSinglePagePdf();

        var promptsMap = new Dictionary<string, PromptVersion>(seed, StringComparer.Ordinal);
        PromptVersion MakePrompt(string task, long version, string body)
        {
            var template = new PromptTemplate(body);
            return new PromptVersion(task, version, template.ValidateAndHash(task), version, template);
        }
        promptsMap["ocr.vision.table"] = MakePrompt("ocr.vision.table", 1, "table-policy-v1");
        promptsMap["ocr.vision.figure"] = MakePrompt("ocr.vision.figure", 1, "figure-policy-v1");
        var promptSource = new MutableMapPromptSource(promptsMap.ToFrozenDictionary(StringComparer.Ordinal));

        var tenantId = Guid.NewGuid();
        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenantId,
            prompts: new PromptSession(promptSource, NullLogger<PromptSession>.Instance, "Gemini", "gemini-test")))
        {
            await parser.ParseAsync(new MemoryStream(pdfBytes), "region-prompt.pdf");
            activeType = "figure";
            await parser.ParseAsync(new MemoryStream(pdfBytes), "region-prompt.pdf");
        }

        Assert.Equal("table-policy-v1", seenSystemPrompts[0]);
        Assert.Equal("figure-policy-v1", seenSystemPrompts[1]);

        promptsMap["ocr.vision.table"] = MakePrompt("ocr.vision.table", 2, "table-policy-v2");
        promptSource.Current = promptsMap.ToFrozenDictionary(StringComparer.Ordinal);

        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenantId,
            prompts: new PromptSession(promptSource, NullLogger<PromptSession>.Instance, "Gemini", "gemini-test")))
        {
            activeType = "table";
            await parser.ParseAsync(new MemoryStream(pdfBytes), "region-prompt.pdf");
            activeType = "figure";
            await parser.ParseAsync(new MemoryStream(pdfBytes), "region-prompt.pdf");
        }

        // Updating ocr.vision.table invalidates table cache without invalidating figure cache.
        Assert.Equal(3, seenSystemPrompts.Count);
        Assert.Equal("table-policy-v2", seenSystemPrompts[2]);
    }

    [Fact]
    public async Task LayoutDecoupledJob_ReportsLayoutStatsThroughJobsEndpoint()
    {
        var regions = new[]
        {
            new LayoutRegion("plain_text", 10, 10, 80, 40, 0.95),
            new LayoutRegion("plain_text", 10, 50, 80, 80, 0.95),
            new LayoutRegion("abandon", 0, 0, 10, 10, 0.99),
            new LayoutRegion("plain_text", 10, 10, 80, 40, 0.95)
        };
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDocumentParser>();
            services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
            services.AddSingleton<ILayoutDetector>(new StubDetector(_ => regions));
            services.AddSingleton<IPdfPageRenderer>(new StubRenderer(0));
            services.AddSingleton<IDocumentParser>(sp => new LayoutDecoupledPdfParser(
                sp.GetRequiredService<ILayoutDetector>(), sp.GetRequiredService<IOcrService>(),
                sp.GetRequiredService<IPdfPageRenderer>(), sp.GetRequiredService<PdfEngineReadiness>(),
                sp.GetRequiredService<IOcrPageStorage>(), sp.GetRequiredService<IOptions<IngestionOptions>>()));
        }));
        using var client = factory.CreateClient();
        var pdfBytes = CreateSinglePagePdf();
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(pdfBytes);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "stats.pdf");

        using var upload = await client.PostAsync("/api/documents", form);
        upload.EnsureSuccessStatusCode();
        var jobId = (await upload.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("jobId").GetGuid();

        System.Text.Json.JsonElement job = default;
        for (var i = 0; i < 60; i++)
        {
            job = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/jobs/{jobId}");
            if (job.GetProperty("status").GetString() == "Ready") break;
            await Task.Delay(50);
        }

        Assert.Equal("Ready", job.GetProperty("status").GetString());
        Assert.True(job.TryGetProperty("layoutStats", out var stats) && stats.ValueKind == System.Text.Json.JsonValueKind.Object);
        Assert.Equal(4, stats.GetProperty("totalRegionsDetected").GetInt32());
        Assert.Equal(1, stats.GetProperty("discardedNoiseRegions").GetInt32());
        Assert.Equal(1, stats.GetProperty("duplicateSegments").GetInt32());
        Assert.Equal(2, stats.GetProperty("ocrRegionsProcessed").GetInt32());
    }

    [Fact]
    public async Task GroupsMixedRegionTypesByPromptTaskWhilePreservingXyCutReadingOrder()
    {
        var regions = new[]
        {
            new LayoutRegion("plain_text", 10, 10, 180, 30, 0.95),
            new LayoutRegion("table", 10, 40, 180, 70, 0.95),
            new LayoutRegion("plain_text", 10, 80, 180, 110, 0.95),
            new LayoutRegion("isolate_formula", 10, 120, 180, 150, 0.95),
            new LayoutRegion("table", 10, 160, 180, 190, 0.95),
        };
        var ocr = new RecordingBatchOcrService();
        var parser = new LayoutDecoupledPdfParser(
            new StubDetector(_ => regions),
            ocr,
            new StubRenderer(0),
            new ReadyPdfEngine(),
            new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions { MaxRegionsPerBatch = 6, RegionCropPaddingPx = 0 }));

        var segments = await parser.ParseAsync(new MemoryStream(CreateSinglePagePdf()), "mixed-order.pdf");

        Assert.Equal(["plain_text", "table", "plain_text", "isolate_formula", "table"],
            segments.Select(s => s.SourceMeta?.RegionType ?? "").ToArray());
        Assert.Equal(3, ocr.BatchRegionTypes.Count);
        Assert.All(ocr.BatchRegionTypes, group => Assert.Single(group.Distinct()));
    }

    [Fact]
    public async Task Stage2HighDpiCropScalesTableAndFormulaCoordinatesAndFallsBackCleanlyOnFailure()
    {
        var regions = new[]
        {
            new LayoutRegion("plain_text", 10, 10, 90, 40, 0.95),
            new LayoutRegion("table", 20, 50, 120, 100, 0.95),
            new LayoutRegion("isolate_formula", 40, 120, 140, 160, 0.95)
        };
        var renderer = new HighDpiRecordingRenderer();
        var ocr = new RecordingBatchOcrService();
        var parser = new LayoutDecoupledPdfParser(
            new StubDetector(_ => regions),
            ocr,
            renderer,
            new ReadyPdfEngine(),
            new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions
            {
                RenderScalePx = 2000,
                HighDpiRegionScalePx = 3200,
                RegionCropPaddingPx = 0,
                MaxRegionsPerBatch = 6
            }));

        var segments = await parser.ParseAsync(new MemoryStream(CreateSinglePagePdf()), "high-dpi.pdf");

        Assert.Equal(3, segments.Count);
        Assert.Equal(2, renderer.HighDpiCrops.Count);
        // StubRenderer returns 200x200 image, scale = 3200/200 = 16 -> table (20,50,120,100) => (320, 800, 1600, 800)
        Assert.Contains(renderer.HighDpiCrops, c => c.Scale == 3200 && c.Crop == (320, 800, 1600, 800));
        Assert.Contains(renderer.HighDpiCrops, c => c.Scale == 3200 && c.Crop == (640, 1920, 1600, 640));
        // Bbox must remain mapped in Stage 1 geometry (table 20..120 on 200px wide -> 40..240 on 400pt page)
        var tableSeg = Assert.Single(segments, s => s.SourceMeta?.RegionType == "table");
        Assert.Equal([40d, 200d, 240d, 300d], tableSeg.SourceMeta?.Bbox);

        // If high-DPI Poppler render throws, Stage 2 falls back to Stage 1 SKBitmap crop cleanly
        renderer.ThrowOnHighDpi = true;
        var fallbackSegments = await parser.ParseAsync(new MemoryStream(CreateSinglePagePdf()), "high-dpi-fallback.pdf");
        Assert.Equal(3, fallbackSegments.Count);
    }

    [Fact]
    public async Task VisionOcr_RunsSingleIsolationRetryInSingleModelMode_AndEscalatesWhenConfigured()
    {
        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Gemini"; o.ChatModel = "gemini-fast"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o =>
        {
            o.MaxOcrPagesPerDay = 50;
            o.MaxOcrPagesPerFile = 20;
            o.NeedsReviewThreshold = 0.75;
        });
        await using var provider = services.BuildServiceProvider();

        // 1) Single-model mode: batch of 2 where region 2 has malformed table -> 1 isolation retry fixes it
        var primaryChat = new SequentialJsonChatClient(
            """[{"image":1,"markdown":"Clean paragraph.","confidence":0.95},{"image":2,"markdown":"<table><tr><td>Broken","confidence":0.95}]""",
            """{"markdown":"<table><tr><td>Fixed</td></tr></table>","confidence":0.93}""");
        var ocrSingle = new VisionLlmOcrService(
            primaryChat,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<AiOptions>>(),
            provider.GetRequiredService<IOptions<AuthOptions>>(),
            provider.GetRequiredService<IOptions<IngestionOptions>>(),
            TimeProvider.System);

        var batchImages = new[]
        {
            new OcrPageImageData([10, 1], "image/png", new DocumentSourceMeta(Page: 1, RegionType: "plain_text")),
            new OcrPageImageData([10, 2], "image/png", new DocumentSourceMeta(Page: 1, RegionType: "table"))
        };
        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid(), prompts: PromptBaselineTests.Session()))
        {
            var tel = new OcrBatchTelemetry(2);
            IReadOnlyList<OcrResult> res;
            using (OcrIngestionScope.BeginBatchTelemetry(tel))
                res = await ocrSingle.ExtractPageAsync(batchImages, "single-model", bypassCache: true);

            Assert.Equal(2, primaryChat.Calls);
            Assert.Equal("<table><tr><td>Fixed</td></tr></table>", res[1].MarkdownText);
            Assert.False(tel.Regions[1]?.Escalated ?? false);
        }

        // 2) Opt-in escalation mode: distinct escalation model fixes malformed table and records telemetry
        var primaryFailingChat = new SequentialJsonChatClient(
            """{"markdown":"<table><tr><td>Still broken","confidence":0.94}""");
        var escalationChat = new SequentialJsonChatClient(
            """{"markdown":"<table><tr><td>Escalated OK</td></tr></table>","confidence":0.97}""");
        var ocrEsc = new VisionLlmOcrService(
            primaryFailingChat,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<AiOptions>>(),
            provider.GetRequiredService<IOptions<AuthOptions>>(),
            provider.GetRequiredService<IOptions<IngestionOptions>>(),
            TimeProvider.System,
            escalationResolver: new StubEscalationResolver(escalationChat, "OpenAI", "gpt-6-luna"));

        using (OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid(), prompts: PromptBaselineTests.Session()))
        using (OcrIngestionScope.BeginPage(1))
        {
            var tel = new OcrBatchTelemetry(1);
            IReadOnlyList<OcrResult> res;
            using (OcrIngestionScope.BeginBatchTelemetry(tel))
                res = await ocrEsc.ExtractPageAsync([batchImages[1]], "esc-model", bypassCache: true);

            Assert.Equal(1, primaryFailingChat.Calls);
            Assert.Equal(1, escalationChat.Calls);
            Assert.Equal("<table><tr><td>Escalated OK</td></tr></table>", res[0].MarkdownText);
            Assert.True(tel.Regions[0]?.Escalated);
            Assert.Equal("MalformedHtmlTable", tel.Regions[0]?.EscalationReason);
            Assert.Equal("OpenAI:gpt-6-luna", tel.Regions[0]?.EscalatedModel);
        }
    }

    [Fact]
    public async Task OnnxDetectorAcceptsDynamicOutputDimensionsAndDetectsRegions()
    {
        // Minimal valid ONNX graph (ir_version=7, opset=11):
        //   input  images:  float [-1, 3, -1, -1]
        //   output output0: float [-1, -1, -1] returning runtime [1, 1, 6] = [100, 100, 300, 200, 0.95, 0]
        const string dynamicYoloOnnxBase64 =
            "CAdCBAoAEAs66QIKEwoGaW1hZ2VzEgJzaCIFU2hhcGUKFwoCc2gKAnowCgJlMxICczMiBVNsaWNlChMKAnMzCgJzMxICZXEiBUVxdWFs" +
            "ChsKAmVxEgRvbmVzIgRDYXN0KgkKAnRvoAECGAcKGwoEb25lcwoGdHNoYXBlEgZyc2hhcGUiA011bAofCgNib3gKBnJzaGFwZRIHb3V0" +
            "cHV0MCIHUmVzaGFwZRIBZyoSCAEQB0ICejBKCAAAAAAAAAAAKhIIARAHQgJlM0oIAwAAAAAAAAAqJggDEAdCBnRzaGFwZUoYAQAAAAAA" +
            "AAABAAAAAAAAAAYAAAAAAAAAKiMIBhABQgNib3hKGAAAyEIAAMhCAACWQwAASEMzM3M/AAAAAFopCgZpbWFnZXMSHwodCAESGQoFEgNk" +
            "eW4KAggDCgUSA2R5bgoFEgNkeW5iJgoHb3V0cHV0MBIbChkIARIVCgUSA2R5bgoFEgNkeW4KBRIDZHlu";

        var dir = Directory.CreateTempSubdirectory("docmind-onnx-test-");
        try
        {
            var modelPath = Path.Combine(dir.FullName, "dynamic_yolo.onnx");
            await File.WriteAllBytesAsync(modelPath, Convert.FromBase64String(dynamicYoloOnnxBase64));

            using var detector = new OnnxDocLayoutDetector(Options.Create(new IngestionOptions
            {
                LayoutModelPath = modelPath
            }));
            Assert.Null(detector.UnavailableReason);

            using var bitmap = new SKBitmap(1024, 1024);
            using (var canvas = new SKCanvas(bitmap))
                canvas.Clear(SKColors.White);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);

            var regions = await detector.DetectAsync(png.ToArray());
            var region = Assert.Single(regions);
            Assert.Equal("title", region.RegionType);
            Assert.Equal(100d, region.Left, precision: 3);
            Assert.Equal(100d, region.Top, precision: 3);
            Assert.Equal(300d, region.Right, precision: 3);
            Assert.Equal(200d, region.Bottom, precision: 3);
            Assert.InRange(region.Confidence, 0.94, 0.96);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RecoversUpsideDown180AndNonBlankEmptyLayoutPages()
    {
        byte[] BuildScanPng(bool blank)
        {
            using var bitmap = new SKBitmap(200, 200);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.White);
            if (!blank)
            {
                using var paint = new SKPaint { Color = SKColors.Black };
                canvas.DrawRect(40, 140, 120, 40, paint);
            }
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return encoded.ToArray();
        }

        var upsideDownPng = BuildScanPng(blank: false);
        var pdfBytes = CreateSinglePagePdf();
        var orientationDetector = new ContentOrientationStubDetector(png =>
        {
            using var bmp = SKBitmap.Decode(png)!;
            var topHasInk = Enumerable.Range(0, 80).Any(y => bmp.GetPixel(100, y).Red < 100);
            return topHasInk
                ? [new LayoutRegion("plain_text", 40, 20, 160, 60, 0.94)]
                : [new LayoutRegion("abandon", 40, 140, 160, 180, 0.65)];
        });
        var ocr = new RecordingBatchOcrService();
        var parser = new LayoutDecoupledPdfParser(
            orientationDetector,
            ocr,
            new FixedBytesRenderer(upsideDownPng),
            new ReadyPdfEngine(),
            new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions { MaxRegionsPerBatch = 6, RegionCropPaddingPx = 0 }));

        var segments180 = await parser.ParseAsync(new MemoryStream(pdfBytes), "upside-down.pdf");
        var recovered = Assert.Single(segments180);
        Assert.NotNull(recovered.SourceMeta?.Bbox);
        Assert.Equal(80d, recovered.SourceMeta!.Bbox![0], precision: 6);
        Assert.Equal(40d, recovered.SourceMeta.Bbox[1], precision: 6);
        Assert.Equal(320d, recovered.SourceMeta.Bbox[2], precision: 6);
        Assert.Equal(120d, recovered.SourceMeta.Bbox[3], precision: 6);

        // If all 4 rotations still yield only noise on non-blank paper, fall back to a full-page region.
        var alwaysNoiseParser = new LayoutDecoupledPdfParser(
            new ContentOrientationStubDetector(_ => [new LayoutRegion("abandon", 10, 10, 30, 20, 0.50)]),
            ocr,
            new FixedBytesRenderer(upsideDownPng),
            new ReadyPdfEngine(),
            new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions { MaxRegionsPerBatch = 6, RegionCropPaddingPx = 0 }));

        var fallbackSegments = await alwaysNoiseParser.ParseAsync(new MemoryStream(pdfBytes), "full-fallback.pdf");
        var fullPage = Assert.Single(fallbackSegments);
        Assert.Equal([0d, 0d, 400d, 400d], fullPage.SourceMeta?.Bbox);

        // Pure blank white pages stay empty with 0 OCR calls.
        var blankOcr = new RecordingBatchOcrService();
        var blankParser = new LayoutDecoupledPdfParser(
            new ContentOrientationStubDetector(_ => []),
            blankOcr,
            new FixedBytesRenderer(BuildScanPng(blank: true)),
            new ReadyPdfEngine(),
            new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions { MaxRegionsPerBatch = 6, RegionCropPaddingPx = 0 }));
        Assert.Empty(await blankParser.ParseAsync(new MemoryStream(pdfBytes), "blank.pdf"));
        Assert.Empty(blankOcr.Batches);
    }

    private sealed class FixedBytesRenderer(byte[] pagePng) : IPdfPageRenderer
    {
        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop = null)
            => Task.FromResult(new OcrPageImageData(pagePng, "image/png", new DocumentSourceMeta(Page: page)));
    }

    private sealed class ContentOrientationStubDetector(Func<byte[], IReadOnlyList<LayoutRegion>> detect)
        : ILayoutDetector, IRawLayoutDetector
    {
        public string? UnavailableReason => null;
        public Task<IReadOnlyList<LayoutRegion>> DetectAsync(byte[] pagePng, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LayoutRegion>>(detect(pagePng).Where(r => !r.IsNoise).ToArray());
        public Task<IReadOnlyList<LayoutRegion>> DetectAllAsync(byte[] pagePng, CancellationToken ct = default)
            => Task.FromResult(detect(pagePng));
    }

    private static PromptVersion CreateVisionPrompt(long version, string body)
    {
        var template = new PromptTemplate(body);
        var hash = template.ValidateAndHash("ocr.vision");
        return new PromptVersion("ocr.vision", version, hash, version, template);
    }

    private static byte[] CreateSinglePagePdf() => CreatePdfWithBoxes("/MediaBox [0 0 400 400]");

    private static byte[] CreateThreePagePdf() => CreatePdfWithBoxes(
        "/MediaBox [0 0 400 400]",
        "/MediaBox [0 0 400 400]",
        "/MediaBox [0 0 400 400] /CropBox [100 50 350 300]");

    private static byte[] CreatePdfWithBoxes(params string[] pageBoxes)
    {
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));
        void Object(string text)
        {
            offsets.Add(pdf.Position);
            Write($"{offsets.Count} 0 obj\n{text}\nendobj\n");
        }

        Write("%PDF-1.4\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        var kids = string.Join(' ', Enumerable.Range(0, pageBoxes.Length).Select(i => $"{3 + i * 2} 0 R"));
        Object($"<< /Type /Pages /Kids [{kids}] /Count {pageBoxes.Length} >>");
        for (var i = 0; i < pageBoxes.Length; i++)
        {
            const string content = "q 1 0 0 1 0 0 cm Q\n";
            Object($"<< /Type /Page /Parent 2 0 R {pageBoxes[i]} /Contents {4 + i * 2} 0 R >>");
            Object($"<< /Length {content.Length} >>\nstream\n{content}endstream");
        }

        var xref = pdf.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }

    private sealed class ReadyPdfEngine : PdfEngineReadiness
    {
        public ReadyPdfEngine() : base(null!, null!, Options.Create(new AiOptions())) { }
        public override ValueTask<string?> GetUnavailableReasonAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(null);
    }

    private sealed class StubRenderer(int delayPageOneMs) : IPdfPageRenderer
    {
        public int PixelSeed { get; set; } = 1;

        public async Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop = null)
        {
            if (page == 1 && delayPageOneMs > 0) await Task.Delay(delayPageOneMs, ct);
            using var bitmap = new SKBitmap(200, 200);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor((byte)(page * 40), (byte)(PixelSeed * 50), 128));
            using var paint = new SKPaint { Color = SKColors.Black };
            canvas.DrawRect(10, 10, 10, 10, paint);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return new OcrPageImageData(encoded.ToArray(), "image/png", new DocumentSourceMeta(Page: page));
        }
    }

    private sealed class StubDetector(Func<int, IReadOnlyList<LayoutRegion>> detectForPage) : ILayoutDetector
    {
        public string? UnavailableReason => null;

        public Task<IReadOnlyList<LayoutRegion>> DetectAsync(byte[] pagePng, CancellationToken ct = default)
        {
            using var bitmap = SKBitmap.Decode(pagePng) ?? throw new InvalidDataException("Invalid stub PNG.");
            var page = Math.Max(1, bitmap.GetPixel(0, 0).Red / 40);
            return Task.FromResult(detectForPage(page));
        }
    }

    private sealed class RecordingBatchOcrService : IOcrService, IPageOcrService
    {
        public ConcurrentQueue<(string ContextHint, int Count)> Batches { get; } = new();
        public ConcurrentQueue<string[]> BatchRegionTypes { get; } = new();

        public Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType, string contextHint, CancellationToken ct = default)
            => Task.FromResult(new OcrResult($"OCR:{contextHint}", 0.95));

        public Task<IReadOnlyList<OcrResult>> ExtractPageAsync(IReadOnlyList<OcrPageImageData> images, string contextHint, bool bypassCache, CancellationToken ct = default)
        {
            Batches.Enqueue((contextHint, images.Count));
            BatchRegionTypes.Enqueue(images.Select(img => img.SourceMeta?.RegionType ?? "unknown").ToArray());
            IReadOnlyList<OcrResult> results = images
                .Select((img, idx) => new OcrResult($"OCR {contextHint} #{idx + 1} ({img.SourceMeta?.RegionType})", 0.95))
                .ToArray();
            return Task.FromResult(results);
        }
    }

    private sealed class NoOpOcrPageStorage : IOcrPageStorage
    {
        public Task SavePageImagesAsync(Guid documentId, int pageNumber, IReadOnlyList<OcrPageImageData> images, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<IReadOnlyList<OcrPageImageData>> GetPageImagesAsync(Guid documentId, int pageNumber, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OcrPageImageData>>([]);
        public Task<IReadOnlyList<int>> ListStoredPageNumbersAsync(Guid documentId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<int>>([]);
        public Task DeleteDocumentPagesAsync(Guid documentId, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class MutablePromptSource(PromptVersion initial) : IPromptSource
    {
        public PromptVersion Current { get; set; } = initial;

        public Task<FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct)
            => Task.FromResult(new Dictionary<string, PromptVersion>
            {
                ["ocr.vision"] = Current,
                ["ocr.vision.text"] = Current with { Task = "ocr.vision.text", Hash = Current.Template.ValidateAndHash("ocr.vision.text") },
                ["ocr.vision.table"] = Current with { Task = "ocr.vision.table", Hash = Current.Template.ValidateAndHash("ocr.vision.table") }
            }.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private sealed class SequentialJsonChatClient(params string[] responses) : IChatClient
    {
        public Action? OnCall { get; init; }
        private int _index;
        public int Calls => _index;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            OnCall?.Invoke();
            var i = Interlocked.Increment(ref _index) - 1;
            var text = responses[Math.Min(i, responses.Length - 1)];
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, (await GetResponseAsync(messages, options, cancellationToken)).Text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class MutableMapPromptSource(FrozenDictionary<string, PromptVersion> initial) : IPromptSource
    {
        public FrozenDictionary<string, PromptVersion> Current { get; set; } = initial;
        public Task<FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct)
            => Task.FromResult(Current);
    }

    private sealed class CapturingJsonChatClient(List<string> seenSystemPrompts, params string[] responses) : IChatClient
    {
        private int _index;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages.ToArray();
            lock (seenSystemPrompts)
                seenSystemPrompts.Add(list[0].Text ?? "");
            var i = Interlocked.Increment(ref _index) - 1;
            var text = responses[Math.Min(i, responses.Length - 1)];
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, (await GetResponseAsync(messages, options, cancellationToken)).Text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class HighDpiRecordingRenderer : IPdfPageRenderer
    {
        public List<(int Scale, (int X, int Y, int Width, int Height) Crop)> HighDpiCrops { get; } = [];
        public bool ThrowOnHighDpi { get; set; }

        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop = null)
            => RenderPageAsync(directory, source, page, ct, crop, scalePxOverride: null);

        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop, int? scalePxOverride)
        {
            if (scalePxOverride is int scale && crop is { } rect)
            {
                if (ThrowOnHighDpi) throw new InvalidOperationException("Simulated Poppler high-DPI failure.");
                HighDpiCrops.Add((scale, rect));
            }
            using var bitmap = new SKBitmap(200, 200);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor((byte)(page * 40), 50, 128));
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult(new OcrPageImageData(encoded.ToArray(), "image/png", new DocumentSourceMeta(Page: page)));
        }
    }

    private sealed class StubEscalationResolver(IChatClient client, string provider, string model) : IOcrEscalationResolver
    {
        public ValueTask<(IChatClient Client, string Provider, string Model)?> TryResolveAsync(
            string primaryProvider, string primaryModel, CancellationToken ct = default)
            => ValueTask.FromResult<(IChatClient, string, string)?>((client, provider, model));
    }

    [Theory]
    [InlineData(true, 3, 3)]
    [InlineData(false, 3, 2)]
    [InlineData(true, 2, 2)]
    public async Task Stage2_SeparatesRuledFormIdentifierFromHeadingOnlyWithInkAndSpareBudget(
        bool hasIdentifier, int limit, int expected)
    {
        using var bitmap = new SKBitmap(600, 800);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        using var ink = new SKPaint { Color = SKColors.Black };
        for (var i = 0; i < 45; i++)
        {
            canvas.DrawRect(60 + i * 7, 25, 2, 10, ink);
            canvas.DrawRect(60 + i * 7, 45, 3, 10, ink);
        }
        canvas.DrawRect(420, 20, 2, 41, ink);
        if (hasIdentifier)
            for (var i = 0; i < 18; i++) canvas.DrawRect(448 + i * 6, 25, 2, 8, ink);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var detector = new StubDetector(_ =>
        [
            new LayoutRegion("abandon", 40, 20, 560, 62),
            new LayoutRegion("plain_text", 40, 150, 560, 540)
        ]);
        var parser = new LayoutDecoupledPdfParser(detector, new RecordingBatchOcrService(),
            new FixedBytesRenderer(png.ToArray()), new ReadyPdfEngine(), new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions { MaxRegionsPerPage = limit }));
        var segments = await parser.ParseAsync(new MemoryStream(CreateSinglePagePdf()), "form.pdf");
        Assert.Equal(expected, segments.Count);
        if (expected == 3)
        {
            var identifier = segments[1].SourceMeta!;
            Assert.Equal(1, identifier.Page);
            Assert.Equal("plain_text", identifier.RegionType);
            Assert.InRange(identifier.Bbox![0], 279d, 282d);
            Assert.Equal(identifier.Bbox[0], segments[0].SourceMeta!.Bbox![2]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stage2_RecoversTextBandsInMarginsWithOriginalLabelAndPdfCoordinates(bool upsideDown)
    {
        using var bitmap = new SKBitmap(600, 800);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        if (upsideDown) canvas.RotateDegrees(180, 300, 400);
        using var ink = new SKPaint { Color = SKColors.Black };
        void DrawLine(int y, int glyphs)
        {
            for (var i = 0; i < glyphs; i++)
            {
                var x = 50 + i * 9;
                canvas.DrawRect(x, y, 2, 10, ink);
                canvas.DrawRect(x, y + 4, 6, 2, ink);
                canvas.DrawRect(x + 4, y, 2, 8, ink);
            }
        }
        canvas.DrawRect(100, 250, 400, 80, ink);
        DrawLine(20, 40);
        DrawLine(36, 30);
        DrawLine(70, 9);
        DrawLine(720, 45);
        DrawLine(738, 50);
        DrawLine(782, 3);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var first = true;
        var detector = new ContentOrientationStubDetector(_ =>
        {
            if (upsideDown && first)
            {
                first = false;
                return [];
            }
            return [
                new LayoutRegion("abandon", 40, 715, 560, 755), // two-line note
                new LayoutRegion("plain_text", 40, 200, 560, 580),
                new LayoutRegion("abandon", 40, 15, 560, 50), // form heading with identifier
                new LayoutRegion("abandon", 40, 65, 560, 85), // short running title
                new LayoutRegion("abandon", 40, 775, 560, 798), // page number
                new LayoutRegion("abandon", 40, 590, 560, 615), // blank
                new LayoutRegion("header", 40, 15, 560, 50),
                new LayoutRegion("footer", 40, 715, 560, 755)
            ];
        });
        var folder = Directory.CreateTempSubdirectory("docmind-margin-");
        try
        {
            using var provider = new ServiceCollection().BuildServiceProvider();
            var diagnostics = new ObjectOcrPageStorage(
                new DocMind.Infrastructure.Storage.LocalFileObjectStorage(Options.Create(new ObjectStorageOptions { LocalRoot = folder.FullName })),
                provider.GetRequiredService<IServiceScopeFactory>(), new FileSystemOcrPageStorage(Options.Create(new OcrStorageOptions())));
            var doc = Guid.NewGuid();
            var tenant = Guid.NewGuid();
            using var scope = OcrIngestionScope.Begin(doc, tenant);
            var ocr = new RecordingBatchOcrService();
            var parser = new LayoutDecoupledPdfParser(detector, ocr, new FixedBytesRenderer(png.ToArray()),
                new ReadyPdfEngine(), new NoOpOcrPageStorage(), Options.Create(new IngestionOptions()), diagnostics);
            var pdf = upsideDown ? CreateSinglePagePdf() : CreateThreePagePdf();
            var segments = await parser.ParseAsync(new MemoryStream(pdf), "notes.pdf");

            Assert.Equal(upsideDown ? 3 : 9, segments.Count);
            Assert.All(segments.GroupBy(s => s.PageNumber), group => Assert.Equal(3, group.Count()));
            Assert.All(segments, s => Assert.Equal("plain_text", s.SourceMeta?.RegionType));
            Assert.Equal(upsideDown ? 357.5 : 22.5, segments[2].SourceMeta!.Bbox![1], precision: 5);
            var page = Assert.IsType<OcrPageDiagnostics>(await diagnostics.GetPageDiagnosticsAsync(tenant, doc, 1));
            Assert.Equal(5, page.DiscardedNoiseCount);
            Assert.Equal([2, 1, 0], page.Regions.Select(r => r.RawIndex));
            var note = page.RawDetections[0];
            Assert.Equal("abandon", note.RegionType);
            Assert.False(note.IsNoise);
            Assert.Equal(2, note.KeptOrderIndex);
            var json = System.Text.Json.JsonSerializer.SerializeToElement(note);
            Assert.Equal("MarginText", json.GetProperty("ReclassificationReason").GetString());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Stage2_RescuesColoredStampAndBarcodeAbandonRegionsAsFigure()
    {
        var renderer = new StampAndBarcodeRenderer();
        var detector = new StubDetector(_ =>
        [
            new LayoutRegion("plain_text", 10, 10, 180, 40, 0.95),
            new LayoutRegion("abandon", 20, 60, 140, 110, 0.69),   // Red VERIFIED stamp
            new LayoutRegion("abandon", 20, 130, 180, 175, 0.72),  // High-density vertical barcode
            new LayoutRegion("abandon", 150, 182, 195, 198, 0.92), // Plain monochrome footer page number
        ]);
        var ocr = new RecordingBatchOcrService();
        var parser = new LayoutDecoupledPdfParser(
            detector,
            ocr,
            renderer,
            new ReadyPdfEngine(),
            new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions { MaxRegionsPerBatch = 6, RegionCropPaddingPx = 2, MaxOcrParallelism = 1 }));

        await using var stream = new MemoryStream(CreateSinglePagePdf());
        var segments = await parser.ParseAsync(stream, "stamp-barcode.pdf");

        Assert.Equal(3, segments.Count);
        Assert.Equal(1, segments.Count(s => s.SourceMeta?.RegionType == "plain_text"));
        Assert.Equal(2, segments.Count(s => s.SourceMeta?.RegionType == "figure"));
        Assert.DoesNotContain(segments, s => s.SourceMeta?.RegionType == "abandon");
    }

    private sealed class StampAndBarcodeRenderer : IPdfPageRenderer
    {
        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop = null)
        {
            using var bitmap = new SKBitmap(200, 200);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.White);

            // Red stamp box inside (20, 60, 140, 110)
            using (var red = new SKPaint { Color = new SKColor(210, 30, 30), Style = SKPaintStyle.Stroke, StrokeWidth = 4 })
            {
                canvas.DrawRect(28, 68, 100, 34, red);
                canvas.DrawLine(34, 85, 120, 85, red);
            }

            // Vertical barcode bars inside (20, 130, 180, 175)
            using (var black = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Fill })
            {
                for (var x = 26; x <= 170; x += 5)
                    canvas.DrawRect(x, 136, (x % 10 == 0) ? 2 : 3, 30, black);

                // Small monochrome page number in bottom-right corner (150, 182, 195, 198)
                canvas.DrawRect(170, 188, 6, 6, black);
            }

            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult(new OcrPageImageData(encoded.ToArray(), "image/png", new DocumentSourceMeta(Page: page)));
        }
    }
}
