using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed record EmbeddingContext(
    string Document,
    int? Page,
    string? Section,
    string? Category = null,
    IReadOnlyList<string>? Tags = null,
    string? DocumentEmbeddingSignature = null)
{
    public string Prefix(string content)
    {
        var categoryPart = !string.IsNullOrWhiteSpace(Category) ? $" | Category: {Category}" : "";
        var tagsPart = Tags is { Count: > 0 } ? $" | Tags: {string.Join(", ", Tags)}" : "";
        return $"[{Document}{categoryPart}{tagsPart} | {(Page.HasValue ? $"Page {Page}" : "")} | {Section}]\n{content}";
    }
}

public static class EmbeddingSignatureFormatter
{
    /// <summary>
    /// Appends ':ctx' only when ContextualPrefix is enabled so existing non-contextual signatures remain valid.
    /// </summary>
    public static string Format(string provider, string model, int dimensions, bool contextualPrefix)
        => contextualPrefix
            ? $"{provider}:{model}:{dimensions}:ctx"
            : $"{provider}:{model}:{dimensions}";
}

public sealed record EmbeddingPolicy(
    bool ContextualPrefix,
    int MaxBatchInputs = EmbeddingBatchExecutor.DefaultMaxBatchInputs,
    int MaxBatchTokens = EmbeddingBatchExecutor.DefaultMaxBatchTokens,
    int MaxInputTokens = EmbeddingBatchExecutor.DefaultMaxInputTokens,
    string ModelSignature = "default");

public sealed record RagContextPolicy(
    int FullContextMaxTokens = 0,
    int? ChatMaxOutputTokens = null,
    int QueryRewriteMaxOutputTokens = 512,
    int TreeSummaryMaxOutputTokens = 800,
    int GroundingJudgeMaxOutputTokens = 2048,
    int EvaluationMaxOutputTokens = 1200,
    int QueryRewriteTimeoutMs = 8000,
    bool EnableQueryRewrite = true,
    Func<CancellationToken, ValueTask<(int FullContextMaxTokens, int? ChatMaxOutputTokens)>>? RuntimeBudgetResolver = null,
    int EvaluationAnswerTimeoutMs = 60_000,
    int GroundingJudgeTimeoutMs = 45_000,
    int CloudFirstTokenTimeoutSec = 45,
    int LocalFirstTokenTimeoutSec = 120,
    RetrievalMode DefaultRetrievalMode = RetrievalMode.Fast,
    int MaxRetrievalRounds = 2,
    int MaxToolCallsPerRequest = 4,
    int MaxRetrievalBudgetMs = 20_000,
    int MaxSupplementaryEvidenceTokens = 16_000)
{
    public ValueTask<(int FullContextMaxTokens, int? ChatMaxOutputTokens)> ResolveRuntimeBudgetAsync(CancellationToken ct = default)
        => RuntimeBudgetResolver is null
            ? ValueTask.FromResult((FullContextMaxTokens, ChatMaxOutputTokens))
            : RuntimeBudgetResolver(ct);
}

public sealed record ChunkingPolicy(int MaxChars = 800, int OverlapChars = 150);

/// <summary>
/// Shared bounded sub-batching and conservative token guard aligned with OpenAI Embeddings request limits
/// (2,048 inputs/request, 300,000 tokens/request, 8,192 tokens/input).
/// </summary>
public static class EmbeddingBatchExecutor
{
    public const int DefaultMaxBatchInputs = 128;
    public const int DefaultMaxBatchTokens = 150_000;
    public const int DefaultMaxInputTokens = 7_500;
    public const int ApiMaxBatchInputs = 2_048;
    public const int ApiMaxBatchTokens = 300_000;
    public const int ApiMaxInputTokens = 8_192;

    public static async Task<float[][]> GenerateInBatchesAsync(
        IEmbeddingGenerator<string, Embedding<float>> generator,
        IReadOnlyList<string> inputs,
        EmbeddingPolicy? policy,
        CancellationToken ct = default)
        => (await GenerateInBatchesWithStatsAsync(generator, inputs, policy, ct)).Vectors;

    public static async Task<(float[][] Vectors, int CacheHits)> GenerateInBatchesWithStatsAsync(
        IEmbeddingGenerator<string, Embedding<float>> generator,
        IReadOnlyList<string> inputs,
        EmbeddingPolicy? policy,
        CancellationToken ct = default)
    {
        if (inputs.Count == 0) return ([], 0);

        var maxInputTokens = ClampMaxInputTokens(policy);
        var maxBatchInputs = ClampMaxBatchInputs(policy);
        var maxBatchTokens = ClampMaxBatchTokens(policy, maxInputTokens);

        var results = new List<float[]>(inputs.Count);
        var batch = new List<string>(Math.Min(maxBatchInputs, inputs.Count));
        var batchTokens = 0;
        var cacheHits = 0;

        foreach (var raw in inputs)
        {
            ct.ThrowIfCancellationRequested();
            var (prepared, tokens) = PrepareInput(raw, maxInputTokens);

            if (batch.Count > 0 && (batch.Count >= maxBatchInputs || batchTokens + tokens > maxBatchTokens))
            {
                cacheHits += await FlushBatchAsync(generator, batch, results, ct);
                batch.Clear();
                batchTokens = 0;
            }

            batch.Add(prepared);
            batchTokens += tokens;
        }

        if (batch.Count > 0)
            cacheHits += await FlushBatchAsync(generator, batch, results, ct);

        return (results.ToArray(), cacheHits);
    }

    public static async Task<float[]> GenerateSingleAsync(
        IEmbeddingGenerator<string, Embedding<float>> generator,
        string input,
        EmbeddingPolicy? policy,
        CancellationToken ct = default)
    {
        var vectors = await GenerateInBatchesAsync(generator, [input], policy, ct);
        return vectors[0];
    }

    /// <summary>
    /// Truncates only the string sent to the embedding endpoint when estimated tokens exceed the configured cap,
    /// leaving stored document/chunk content untouched.
    /// </summary>
    internal static (string Text, int EstimatedTokens) PrepareInput(string input, int maxInputTokens)
    {
        if (string.IsNullOrEmpty(input)) return (" ", 1);

        // Fast upper bound: even 1 token per UTF-16 char cannot reach maxInputTokens.
        if (input.Length <= maxInputTokens)
            return (input, EstimateTokens(input));

        var asciiCount = 0;
        var nonAsciiCount = 0;
        var cut = input.Length;

        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] <= 0x7F) asciiCount++;
            else nonAsciiCount++;

            if (EstimateFromCounts(asciiCount, nonAsciiCount) > maxInputTokens)
            {
                cut = i;
                break;
            }
        }

        if (cut == input.Length)
            return (input, Math.Max(1, EstimateFromCounts(asciiCount, nonAsciiCount)));

        if (cut > 0 && char.IsHighSurrogate(input[cut - 1]))
            cut--;

        var sliced = cut > 0 ? input[..cut] : input[..1];
        return (sliced, Math.Min(maxInputTokens, EstimateTokens(sliced)));
    }

    public static int EstimateTokens(string input)
    {
        if (string.IsNullOrEmpty(input)) return 1;
        var asciiCount = 0;
        var nonAsciiCount = 0;
        foreach (var ch in input)
        {
            if (ch <= 0x7F) asciiCount++;
            else nonAsciiCount++;
        }
        return Math.Max(1, EstimateFromCounts(asciiCount, nonAsciiCount));
    }

    private static int EstimateFromCounts(int asciiCount, int nonAsciiCount)
        => nonAsciiCount + (asciiCount + 2) / 3;

    private static int ClampMaxInputTokens(EmbeddingPolicy? policy)
        => Math.Clamp(policy?.MaxInputTokens ?? DefaultMaxInputTokens, 1, ApiMaxInputTokens);

    private static int ClampMaxBatchInputs(EmbeddingPolicy? policy)
        => Math.Clamp(policy?.MaxBatchInputs ?? DefaultMaxBatchInputs, 1, ApiMaxBatchInputs);

    private static int ClampMaxBatchTokens(EmbeddingPolicy? policy, int maxInputTokens)
        => Math.Max(maxInputTokens, Math.Clamp(policy?.MaxBatchTokens ?? DefaultMaxBatchTokens, 1_000, ApiMaxBatchTokens));

    private static async Task<int> FlushBatchAsync(
        IEmbeddingGenerator<string, Embedding<float>> generator,
        List<string> batch,
        List<float[]> destination,
        CancellationToken ct)
    {
        var generated = await generator.GenerateAsync(batch, cancellationToken: ct);
        if (generated.Count != batch.Count)
            throw new InvalidDataException($"Embedding generator returned {generated.Count} vectors for {batch.Count} inputs.");

        foreach (var item in generated)
        {
            var vector = item.Vector.ToArray();
            if (vector.Length == 0 || vector.Any(value => !float.IsFinite(value)))
                throw new InvalidDataException("Embedding generator returned an empty or non-finite vector.");
            destination.Add(vector);
        }

        return generated.AdditionalProperties?.TryGetValue("docmind_cache_hits", out var rawHits) == true
            && rawHits is int hits
            ? hits
            : 0;
    }
}
