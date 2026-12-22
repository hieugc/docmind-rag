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
}
