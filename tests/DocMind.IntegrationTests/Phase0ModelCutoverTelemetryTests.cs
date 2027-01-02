using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.IntegrationTests;

public sealed class Phase0ModelCutoverTelemetryTests
{
    [Fact]
    public void RagOptions_DefaultOutputBudgets_AreRaisedForReasoningSafeJson()
    {
        var opts = new RagOptions();
        Assert.True(opts.QueryRewriteMaxOutputTokens >= 512, $"Expected >= 512, actual {opts.QueryRewriteMaxOutputTokens}");
        Assert.True(opts.TreeSummaryMaxOutputTokens >= 800, $"Expected >= 800, actual {opts.TreeSummaryMaxOutputTokens}");
    }

    [Fact]
    public async Task AgentPlanner_WhenClientThrows_IncrementsFallbackCounter()
    {
        var recorded = new ConcurrentBag<(string Name, long Value)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, ml) =>
        {
            if (instrument.Meter.Name == DocMindTelemetry.ServiceName && instrument.Name == "docmind.planner.fallback")
                ml.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
            recorded.Add((instrument.Name, measurement)));
        listener.Start();

        var prompts = new PromptSession(FixedPromptSource.FromSeed(), NullLogger<PromptSession>.Instance, "OpenAI", "gpt-6-luna");
        var planner = new AgentPlanner(new ThrowingChatClient(), prompts);
        var plan = await planner.PlanAsync("Compare all quotes", [], CancellationToken.None);

        Assert.Empty(plan.Steps);
        Assert.Contains(recorded, r => r.Name == "docmind.planner.fallback" && r.Value == 1);
    }

    [Fact]
    public async Task HttpCrossEncoderReranker_FallbackWithMinScore_FiltersWeakNoiseCandidates()
    {
        var factory = new StubHttpClientFactory(new FailingHandler(new HttpRequestException("simulated timeout")));
        var reranker = new HttpCrossEncoderReranker(
            factory,
            new Uri("http://127.0.0.1:8081/rerank"),
            "tei",
            model: null,
            key: null,
            timeoutMs: 1000,
            minScore: 0.05);

        var weakNoise = new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "irrelevant.pdf", 0, "Unrelated content", null, 1, VectorScore: 0.05, LexicalScore: 0.0, RrfScore: 0.016);
        var outcome = await reranker.RerankAsync("pricing for SKU-999", [weakNoise], topK: 5, CancellationToken.None);

        Assert.True(outcome.FallbackUsed);
        Assert.True(outcome.CutoffApplied, "Fallback with configured MinScore must apply calibrated floor instead of CutoffApplied=false.");
        Assert.Empty(outcome.Results);

        // Exact lexical matches and strong vector matches survive fallback filtering.
        var lexicalMatch = new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "price.pdf", 0, "SKU-999 price is 120 USD", null, 1, VectorScore: 0.10, LexicalScore: 0.5, RrfScore: 0.03);
        var strongVector = new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "spec.pdf", 1, "SKU-999 detailed spec", null, 1, VectorScore: 0.72, LexicalScore: 0.0, RrfScore: 0.02);
        var mixed = await reranker.RerankAsync("pricing for SKU-999", [weakNoise, lexicalMatch, strongVector], topK: 5, CancellationToken.None);
        Assert.True(mixed.CutoffApplied);
        Assert.Equal(2, mixed.Results.Count);
        Assert.Equal(1, mixed.FilteredCount);

        // Without MinScore configured, fallback preserves pass-through semantics (CutoffApplied=false).
        var noCutoffReranker = new HttpCrossEncoderReranker(factory, new Uri("http://127.0.0.1:8081/rerank"), "tei", null, null, timeoutMs: 1000, minScore: null);
        var passThrough = await noCutoffReranker.RerankAsync("q", [weakNoise], topK: 5, CancellationToken.None);
        Assert.False(passThrough.CutoffApplied);
        Assert.Single(passThrough.Results);
    }

    [Fact]
    public async Task HttpCrossEncoderReranker_SplitsQueueTimeoutFromHttpTimeout()
    {
        var recorded = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, ml) =>
        {
            if (instrument.Meter.Name == DocMindTelemetry.ServiceName && instrument.Name == "docmind.reranker.fallback")
                ml.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "reason" && tag.Value is string s) recorded.Add(s);
        });
        listener.Start();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new StubHttpClientFactory(new SlowHandler(async ct =>
        {
            await gate.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""[{"index":0,"score":0.9}]""", System.Text.Encoding.UTF8, "application/json")
            };
        }));

        var reranker = new HttpCrossEncoderReranker(
            factory, new Uri("http://127.0.0.1:8081/rerank"), "tei", null, null,
            timeoutMs: 2000, minScore: null, maxConcurrency: 1, queueTimeoutMs: 120);
        var item = new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "a.pdf", 0, "hello", null, 1, 0.8, 0.5, 0.5);

        var first = reranker.RerankAsync("q1", [item], 1);
        await Task.Delay(30);
        var second = await reranker.RerankAsync("q2", [item], 1);
        gate.TrySetResult();
        await first;

        Assert.True(second.FallbackUsed);
        Assert.Contains("bulkhead_queue_timeout", recorded);
    }

    [Fact]
    public void RetrievalMetrics_BackwardCompatibleWithLegacyJsonWithoutPhase0Fields()
    {
        const string legacyJson = """{"retrievalMs":42,"embeddingMs":12,"candidateCount":5,"provider":"OpenAI"}""";
        var parsed = JsonSerializer.Deserialize<RetrievalMetrics>(legacyJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(parsed);
        Assert.Equal(42, parsed.RetrievalMs);
        Assert.Null(parsed.PlannerMs);
        Assert.Null(parsed.RewriteMs);
        Assert.Null(parsed.InputTokens);
        Assert.Null(parsed.AgentPromptHash);
    }

    [PostgresFact]
    public async Task SystemSettings_RemapsDeprecatedPersistedModels_AndExcludesGpt41MiniFromPresets()
    {
        using var factory = new DocMindWebFactory();
        var catalog = factory.Services.GetRequiredService<IAiProviderCatalog>();
        var caps = await catalog.GetCapabilitiesAsync();
        var openAi = Assert.Single(caps.Providers, p => p.Provider == "OpenAI");
        Assert.DoesNotContain("gpt-4.1-mini", openAi.Models);
        Assert.Contains("gpt-6-luna", openAi.Models);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var row = await db.SystemSettings.FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId);
            if (row is null)
            {
                row = new SystemSettings { Id = SystemSettings.SingletonId };
                db.SystemSettings.Add(row);
            }
            row.ChatProvider = "OpenAI";
            row.ChatModel = "gpt-4.1-mini";
            row.OcrProvider = "Gemini";
            row.OcrModel = "gemini-2.5-flash";
            await db.SaveChangesAsync();
        }

        var provider = factory.Services.GetRequiredService<ISystemSettingsProvider>();
        provider.Invalidate();
        var effective = await provider.GetCurrentAsync();
        Assert.DoesNotContain("gpt-4.1-mini", effective.ChatModel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("gemini-2.5-flash", effective.OcrModel, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ThrowingChatClient : IChatClient
    {
        public ChatClientMetadata Metadata => new("ThrowingFake");
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new HttpRequestException("simulated planner outage");
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FailingHandler(Exception failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(failure);
    }

    private sealed class SlowHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(cancellationToken);
    }
}
