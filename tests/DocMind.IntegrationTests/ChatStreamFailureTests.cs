using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using DocMind.Domain.Models;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class ChatStreamFailureTests
{
    [Fact]
    public async Task MidStreamFailure_EmitsSafeErrorAfterPartialToken_WithoutDone()
    {
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IChatClient>(new FaultingChatClient())));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/chat/stream", new ChatRequest("Explain the policy"));
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var payload = await response.Content.ReadAsStringAsync();
        var citations = payload.IndexOf("\"type\":\"citations\"", StringComparison.Ordinal);
        var token = payload.IndexOf("\"type\":\"token\"", StringComparison.Ordinal);
        var error = payload.IndexOf("\"type\":\"error\"", StringComparison.Ordinal);
        Assert.True(citations >= 0 && token > citations && error > token, payload);
        Assert.Contains("partial answer", payload);
        Assert.Contains("Answer generation failed. Please try again.", payload);
        Assert.DoesNotContain("provider secret", payload);
        Assert.DoesNotContain("\"type\":\"done\"", payload);
    }

    private sealed class FaultingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "partial answer");
            throw new InvalidOperationException("provider secret");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
