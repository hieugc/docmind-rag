using System.Net;
using System.ClientModel;
using System.ClientModel.Primitives;
using OpenAI;
using OpenAI.Chat;
using DocMind.Application.Services;

namespace DocMind.UnitTests;

public class RetryPolicyTests
{
    [Theory]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    public void ClassifiesHttpStatus(int status, bool expected)
    {
        var ex = new HttpRequestException("test", null, (HttpStatusCode)status);
        Assert.Equal(expected, RetryPolicy.IsTransient(ex));
    }

    [Theory]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(503, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    public async Task ClassifiesSdkFailuresWithoutSdkRetries(int status, bool expected)
    {
        using var handler = new StatusHandler((HttpStatusCode)status);
        using var http = new HttpClient(handler);
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("https://example.test/"),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0)
        };
        var chat = new OpenAIClient(new ApiKeyCredential("fake"), options).GetChatClient("fake");
        var ex = await Assert.ThrowsAsync<ClientResultException>(async () => await chat.CompleteChatAsync([new UserChatMessage("test")]));
        Assert.Equal(status, ex.Status);
        Assert.Equal(expected, RetryPolicy.IsTransient(ex));
        Assert.Equal(1, handler.Calls);
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{\"error\":{\"message\":\"fake\"}}") });
        }
    }

    [Fact]
    public void ClassifiesNetworkAndOtherFailures()
    {
        Assert.True(RetryPolicy.IsTransient(new HttpRequestException("network")));
        Assert.False(RetryPolicy.IsTransient(new OperationCanceledException()));
        Assert.False(RetryPolicy.IsTransient(new InvalidOperationException()));
    }

    [Theory]
    [InlineData(429, true)]
    [InlineData(503, true)]
    [InlineData(408, false)]
    [InlineData(500, false)]
    [InlineData(400, false)]
    public void ClassifiesRateLimitAndOverloadSeparately(int status, bool expected)
    {
        var ex = new HttpRequestException("limit", null, (HttpStatusCode)status);
        Assert.Equal(expected, RetryPolicy.IsRateLimitedOrOverloaded(ex));
    }

    [Fact]
    public async Task DelayRateLimitAsync_UsesRetryAfterHeaderOrExponentialBackoff()
    {
        var timer = new InstantTimerProvider();
        using var retryAfterHandler = new RetryAfterHandler("7");
        using var retryHttp = new HttpClient(retryAfterHandler);
        var opts = new OpenAIClientOptions
        {
            Endpoint = new Uri("https://example.test/"),
            Transport = new HttpClientPipelineTransport(retryHttp),
            RetryPolicy = new ClientRetryPolicy(0)
        };
        var chat = new OpenAIClient(new ApiKeyCredential("fake"), opts).GetChatClient("fake");
        var sdkEx = await Assert.ThrowsAsync<ClientResultException>(async () => await chat.CompleteChatAsync([new UserChatMessage("ping")]));

        Assert.Equal(TimeSpan.FromSeconds(7), RetryPolicy.TryGetRetryAfter(sdkEx, timer));
        await RetryPolicy.DelayRateLimitAsync(sdkEx, 1, timer, CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(7), timer.Delays[0]);

        var plain429 = new HttpRequestException("rate", null, HttpStatusCode.TooManyRequests);
        await RetryPolicy.DelayRateLimitAsync(plain429, 1, timer, CancellationToken.None);
        await RetryPolicy.DelayRateLimitAsync(plain429, 2, timer, CancellationToken.None);
        Assert.True(timer.Delays[1] >= TimeSpan.FromSeconds(3));
        Assert.True(timer.Delays[2] >= TimeSpan.FromSeconds(6));
    }

    private sealed class RetryAfterHandler(string? retryAfterValue, string? body = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var msg = new HttpResponseMessage((HttpStatusCode)429)
            {
                Content = new StringContent(body ?? "{\"error\":{\"message\":\"rate_limited\"}}")
            };
            if (!string.IsNullOrEmpty(retryAfterValue))
                msg.Headers.TryAddWithoutValidation("Retry-After", retryAfterValue);
            return Task.FromResult(msg);
        }
    }

    [Fact]
    public async Task DelayRateLimitAsync_ParsesGeminiJsonRetryDelayBodyWhenHeaderMissing()
    {
        var timer = new InstantTimerProvider();
        const string gemini429Body = """
            [{
              "error": {
                "code": 429,
                "message": "You exceeded your current quota.\nPlease retry in 9.284186627s.",
                "status": "RESOURCE_EXHAUSTED",
                "details": [
                  {
                    "@type": "type.googleapis.com/google.rpc.RetryInfo",
                    "retryDelay": "9s"
                  }
                ]
              }
            }]
            """;
        using var handler = new RetryAfterHandler(null, gemini429Body);
        using var http = new HttpClient(handler);
        var opts = new OpenAIClientOptions
        {
            Endpoint = new Uri("https://example.test/"),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0)
        };
        var chat = new OpenAIClient(new ApiKeyCredential("fake"), opts).GetChatClient("fake");
        var sdkEx = await Assert.ThrowsAsync<ClientResultException>(
            async () => await chat.CompleteChatAsync([new UserChatMessage("ping")]));

        var parsed = RetryPolicy.TryGetRetryAfter(sdkEx, timer);
        Assert.NotNull(parsed);
        Assert.True(parsed!.Value >= TimeSpan.FromSeconds(10), $"Expected >=10s safety delay, got {parsed}");

        await RetryPolicy.DelayRateLimitAsync(sdkEx, 1, timer, CancellationToken.None);
        Assert.Equal(parsed.Value, Assert.Single(timer.Delays));
    }

    [Fact]
    public async Task IsRateLimitedOrOverloaded_ReturnsFalseWhenDailyQuotaExhausted()
    {
        const string geminiRpdBody = """
            [{
              "error": {
                "code": 429,
                "message": "Quota exceeded for metric: generate_content_free_tier_requests, limit: 500, description: Generate content requests per day limit exceeded on Free Tier.\nPlease retry in 21h17m35.71953291s.",
                "status": "RESOURCE_EXHAUSTED"
              }
            }]
            """;
        using var handler = new RetryAfterHandler(null, geminiRpdBody);
        using var http = new HttpClient(handler);
        var opts = new OpenAIClientOptions
        {
            Endpoint = new Uri("https://example.test/"),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0)
        };
        var chat = new OpenAIClient(new ApiKeyCredential("fake"), opts).GetChatClient("fake");
        var sdkEx = await Assert.ThrowsAsync<ClientResultException>(
            async () => await chat.CompleteChatAsync([new UserChatMessage("ping")]));

        Assert.False(RetryPolicy.IsRateLimitedOrOverloaded(sdkEx));
    }

    private sealed class InstantTimerProvider : TimeProvider
    {
        public List<TimeSpan> Delays { get; } = [];
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);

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
}
