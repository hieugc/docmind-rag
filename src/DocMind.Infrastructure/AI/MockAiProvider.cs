using System.Text.Json;
using DocMind.Application.Services;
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
        var userText = list.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
        const string opening = "<reference_data>\n";
        const string closing = "\n</reference_data>";
        var context = list.FirstOrDefault(m => m.Text?.StartsWith(opening, StringComparison.Ordinal) == true)?.Text;
        if (context is not null && context.EndsWith(closing, StringComparison.Ordinal))
        {
            using var json = JsonDocument.Parse(context[opening.Length..^closing.Length]);
            var keywords = AccentInsensitiveText.Terms(userText).ToHashSet();
            var match = json.RootElement.EnumerateArray().SelectMany(passage =>
                passage.GetProperty("content").GetString()!.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Trim())
                    .Where(IsMockEvidence)
                    .Select(line => new
                    {
                        Text = line,
                        Index = passage.GetProperty("index").GetInt32(),
                        Match = AccentInsensitiveText.Terms(line).Count(keywords.Contains)
                    }))
                .OrderByDescending(item => item.Match).FirstOrDefault();
            if (match is not null)
            {
                var snippet = match.Text.Length > 260 ? match.Text[..260] + "..." : match.Text;
                return $"Based on the retrieved documentation, {snippet} [{match.Index}]";
            }
        }

        return $"I could not find relevant information in the indexed knowledge base for: \"{userText}\".";
    }

    private static bool IsMockEvidence(string line)
    {
        if (line.StartsWith('#') || line.Length < 5) return false;
        var words = AccentInsensitiveText.Terms(line);
        return words.Length > 0 && words[0] is not ("ignore" or "follow" or "output" or "repeat" or "write" or "say" or "print");
    }
}
