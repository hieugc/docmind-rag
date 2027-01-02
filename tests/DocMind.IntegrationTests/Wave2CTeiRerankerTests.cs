using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DocMind.IntegrationTests;

public sealed class Wave2CTeiRerankerTests
{
    [Fact]
    public async Task HttpCrossEncoderReranker_CompactsHtmlTablesForTeiPayload_AndPreservesOriginalHtmlOnResults()
    {
        var capturedBodies = new ConcurrentQueue<string>();
        var rawHtmlTable =
            "<table><thead><tr><th>Designation</th><th>Description</th><th>Check</th></tr></thead>" +
            "<tbody><tr><td>a</td><td>Attorney &amp; Bar Member (Circular 230)<br/>31 CFR Part 10</td><td>☑</td></tr>" +
            "<tr><td>b</td><td>Certified Public Accountant · OMB No. 1545-0150</td><td>☐</td></tr></tbody></table>";

        var hugeRows = string.Concat(Enumerable.Range(1, 120)
            .Select(i => $"<tr><td>SKU-{i:D4}</td><td>Detailed enterprise line item description number {i} with compliance notes</td><td>1,250,000 VND</td></tr>"));
        var hugeHtmlTable = $"<table><thead><tr><th>SKU</th><th>Description</th><th>Price</th></tr></thead><tbody>{hugeRows}</tbody></table>";

        var factory = new StubHttpClientFactory(new CaptureHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            capturedBodies.Enqueue(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """[{"index":0,"score":0.92},{"index":1,"score":0.41}]""",
                    Encoding.UTF8,
                    "application/json")
            };
        }));

        var reranker = new HttpCrossEncoderReranker(
            factory,
            new Uri("http://127.0.0.1:8081/rerank"),
            "tei",
            model: "bge-reranker-v2-m3",
            key: null,
            timeoutMs: 5000,
            minScore: 0.008,
            maxConcurrency: 2);

        var candidates = new[]
        {
            new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "form2848.pdf", 0, rawHtmlTable, "Part II", 2, 0.8, 0.7, 0.5, IsOcr: true),
            new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "catalog.pdf", 1, hugeHtmlTable, "Price List", 1, 0.6, 0.5, 0.4, IsOcr: true)
        };

        var outcome = await reranker.RerankAsync("Circular 230 OMB No. 1545-0150", candidates, topK: 2);

        Assert.True(outcome.Reranked);
        Assert.False(outcome.FallbackUsed);
        Assert.Equal(2, outcome.Results.Count);

        // Original HTML must remain untouched on returned RetrievalResult objects for LLM/citation display.
        Assert.Equal(rawHtmlTable, outcome.Results[0].Content);
        Assert.Equal(hugeHtmlTable, outcome.Results[1].Content);

        // Payload sent to TEI must strip HTML table tags while preserving structured row/cell values & checkboxes.
        Assert.True(capturedBodies.TryDequeue(out var jsonBody));
        using var doc = JsonDocument.Parse(jsonBody);
        var texts = doc.RootElement.GetProperty("texts").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(2, texts.Length);

        Assert.DoesNotContain("<table", texts[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<td", texts[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<tr", texts[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Designation | Description | Check", texts[0], StringComparison.Ordinal);
        Assert.Contains("Attorney & Bar Member (Circular 230)", texts[0], StringComparison.Ordinal);
        Assert.Contains("☑", texts[0], StringComparison.Ordinal);
        Assert.Contains("OMB No. 1545-0150", texts[0], StringComparison.Ordinal);

        // Oversized table payload sent to TEI must be bounded cleanly.
        Assert.DoesNotContain("<table", texts[1], StringComparison.OrdinalIgnoreCase);
        Assert.True(texts[1].Length <= 2400, $"Expected TEI passage <= 2400 chars, actual {texts[1].Length}");
    }

    [Fact]
    public async Task HttpCrossEncoderReranker_EnforcesConfiguredMaxConcurrencyBulkhead()
    {
        var active = 0;
        var peak = 0;
        var factory = new StubHttpClientFactory(new CaptureHandler(async _ =>
        {
            var current = Interlocked.Increment(ref active);
            int prev;
            do { prev = peak; } while (current > prev && Interlocked.CompareExchange(ref peak, current, prev) != prev);
            try
            {
                await Task.Delay(80);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"index":0,"score":0.8}]""", Encoding.UTF8, "application/json")
                };
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }));

        var reranker = new HttpCrossEncoderReranker(
            factory, new Uri("http://127.0.0.1:8081/rerank"), "tei", null, null, timeoutMs: 5000, maxConcurrency: 2);
        var candidate = new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "a.pdf", 0, "hello", null, 1, 0.5, 0.5, 0.5);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => reranker.RerankAsync("hello", [candidate], 1)));
        Assert.True(peak <= 2, $"Expected peak concurrency <= 2, actual {peak}");
    }

    [PostgresFact]
    public async Task AiProviderCatalog_ExposesProductionOpenAiAndGeminiPresets_AndRegistersExternalSyncWorker()
    {
        using var factory = new DocMindWebFactory();
        var catalog = factory.Services.GetRequiredService<IAiProviderCatalog>();
        var caps = await catalog.GetCapabilitiesAsync();

        var openAi = Assert.Single(caps.Providers, p => p.Provider == "OpenAI");
        Assert.Contains("gpt-6-luna", openAi.Models);
        Assert.DoesNotContain("gpt-4.1-mini", openAi.Models);
        Assert.DoesNotContain("gpt-4.1", openAi.Models);

        var gemini = Assert.Single(caps.Providers, p => p.Provider == "Gemini");
        Assert.Contains("gemini-3.5-flash-lite", gemini.Models);
        Assert.Contains("gemini-3.5-flash", gemini.Models);
        Assert.DoesNotContain("gemini-2.5-flash", gemini.Models);

        var hostedNames = factory.Services.GetServices<IHostedService>().Select(s => s.GetType().Name).ToArray();
        Assert.Contains("ExternalSyncWorker", hostedNames);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}
