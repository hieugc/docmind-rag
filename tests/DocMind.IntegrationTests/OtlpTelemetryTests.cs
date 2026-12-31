using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocMind.Api;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace DocMind.IntegrationTests;

public sealed class OtlpTelemetryTests
{
    [Fact]
    public async Task HttpCrossEncoderReranker_FallbackIncrementsMeterCounter()
    {
        var recorded = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, ml) =>
        {
            if (instrument.Meter.Name == DocMindTelemetry.ServiceName && instrument.Name == "docmind.reranker.fallback")
                ml.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags) map[tag.Key] = tag.Value;
            recorded.Add((instrument.Name, measurement, map));
        });
        listener.Start();

        var logs = new ConcurrentBag<string>();
        var logger = new CapturingLogger<HttpCrossEncoderReranker>(logs);
        var factory = new StubHttpClientFactory(new FailingHttpHandler(new HttpRequestException("simulated tei outage")));
        var reranker = new HttpCrossEncoderReranker(
            factory,
            new Uri("http://127.0.0.1:8081/rerank"),
            "tei",
            model: null,
            key: "super-secret-api-key-999",
            timeoutMs: 1000,
            logger: logger);

        var candidates = new[]
        {
            new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "quote.pdf", 0, "Secret document body", null, 1, 0.9, 0.8, 0.85)
        };

        var outcome = await reranker.RerankAsync("sensitive user query text", candidates, 1, CancellationToken.None);

        Assert.True(outcome.FallbackUsed);
        Assert.False(outcome.Reranked);
        var entry = Assert.Single(recorded);
        Assert.Equal(1, entry.Value);
        Assert.Equal("http_error", entry.Tags["reason"]?.ToString());
        Assert.Equal("tei", entry.Tags["api"]?.ToString());

        var logLine = Assert.Single(logs);
        Assert.Contains("http_error", logLine, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive user query text", logLine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Secret document body", logLine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("super-secret-api-key-999", logLine, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RetryFileLoggerProvider_DroppedEventIncrementsMeterCounter()
    {
        var recorded = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, ml) =>
        {
            if (instrument.Meter.Name == DocMindTelemetry.ServiceName && instrument.Name == "docmind.retry_log.dropped")
                ml.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags) map[tag.Key] = tag.Value;
            recorded.Add((instrument.Name, measurement, map));
        });
        listener.Start();

        var tempDir = Directory.CreateTempSubdirectory("docmind-retry-drop-");
        try
        {
            using var provider = new RetryFileLoggerProvider(Path.Combine(tempDir.FullName, "retry.jsonl"));
            var logger = provider.CreateLogger("DocMind.Test");
            logger.LogWarning(
                new EventId(RetryFileLoggerProvider.RetryEventId, "Retry"),
                "Retry {OperationId} {Attempt} {FailureType} {Outcome}",
                new string('x', 5000), 1, "Timeout", "Retrying");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }

        Assert.Contains(recorded, r => r.Name == "docmind.retry_log.dropped"
            && r.Tags.TryGetValue("reason", out var reason) && reason?.ToString() == "oversized");
    }

    [PostgresFact]
    public async Task OtlpExporter_DisabledByDefault_AndUnreachableOptInCollectorDoesNotBreakChat()
    {
        using var defaultFactory = new DocMindWebFactory();
        using var defaultClient = defaultFactory.CreateClient();
        var defaultHealth = await defaultClient.GetFromJsonAsync<JsonElement>("/api/health");
        Assert.True(defaultHealth.TryGetProperty("otlpEnabled", out var defaultOtlp),
            "/api/health must expose otlpEnabled.");
        Assert.False(defaultOtlp.GetBoolean());

        using var optInFactory = new DocMindWebFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Telemetry:OtlpEndpoint", "http://127.0.0.1:19999");
        });
        using var optInClient = optInFactory.CreateClient();
        var optInHealth = await optInClient.GetFromJsonAsync<JsonElement>("/api/health");
        Assert.True(optInHealth.TryGetProperty("otlpEnabled", out var optInOtlp));
        Assert.True(optInOtlp.GetBoolean());

        var chatRes = await optInClient.PostAsJsonAsync("/api/chat/stream", new ChatRequest("Xin chào"));
        Assert.Equal(HttpStatusCode.OK, chatRes.StatusCode);
        var body = await chatRes.Content.ReadAsStringAsync();
        Assert.Contains("\"type\":\"done\"", body);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FailingHttpHandler(Exception failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(failure);
    }

    private sealed class CapturingLogger<T>(ConcurrentBag<string> messages) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => messages.Add(formatter(state, exception));
    }
}
