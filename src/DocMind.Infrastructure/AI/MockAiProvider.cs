using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace DocMind.Infrastructure.AI;

/// <summary>
/// Deterministic embedding generator and grounded chat client used for zero-key local runs and tests.
/// Projects token n-grams onto a unit-normalized vector so semantically overlapping queries match relevant chunks.
/// </summary>
public sealed partial class MockEmbeddingGenerator(int dimensions = 1536)
    : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var results = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var text in values)
        {
            results.Add(new Embedding<float>(EmbedText(text, dimensions)));
        }

        return Task.FromResult(results);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }

    internal static float[] EmbedText(string text, int dims)
    {
        var vector = new float[dims];
        var tokens = TokenRegex().Matches(text.ToLowerInvariant());

        foreach (Match match in tokens)
        {
            var token = match.Value;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var idx = Math.Abs(BitConverter.ToInt32(hash, 0)) % dims;
            var sign = (hash[4] & 1) == 0 ? 1f : -1f;
            vector[idx] += sign;
        }

        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        if (norm > 0)
        {
            for (var i = 0; i < dims; i++) vector[i] /= norm;
        }

        return vector;
    }

    [GeneratedRegex(@"[a-z0-9]{2,}", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();
}

public sealed class MockChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var answer = BuildGroundedAnswer(messages);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var answer = BuildGroundedAnswer(messages);
        foreach (var word in answer.Split(' '))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant, word + " ");
            await Task.Yield();
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }

    private static string BuildGroundedAnswer(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        var systemText = list.FirstOrDefault(m => m.Role == ChatRole.System)?.Text ?? string.Empty;
        var userText = list.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;

        var firstSourceMarker = systemText.IndexOf("[1] Source:", StringComparison.Ordinal);
        if (firstSourceMarker < 0)
        {
            return $"I could not find relevant information in the indexed knowledge base for: \"{userText}\".";
        }

        var contextSlice = systemText[firstSourceMarker..];
        var lines = contextSlice.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var snippet = lines.Length > 1 ? lines[1].Trim() : lines[0].Trim();
        if (snippet.Length > 260) snippet = snippet[..260] + "...";

        return $"Based on the retrieved documentation, {snippet} [1]";
    }
}
