namespace DocMind.Infrastructure.Options;

public sealed class AiOptions
{
    public const string SectionName = "Ai";

    public string Provider { get; set; } = "Mock";
    public string? ApiKey { get; set; }
    public string? BaseUrl { get; set; }
    public string ChatModel { get; set; } = "gpt-4o-mini";
    public string EmbeddingModel { get; set; } = "text-embedding-3-small";
    public int EmbeddingDimensions { get; set; } = 1536;
    public bool RequestEmbeddingDimensions { get; set; }
}

public sealed class EmbeddingOptions
{
    public const string SectionName = "Embedding";

    /// <summary>
    /// OpenAI's cheapest active embedding model ($0.02 / 1M input tokens, 1,536 native dimensions).
    /// </summary>
    public const string CheapestOpenAiModel = "text-embedding-3-small";

    public bool ContextualPrefix { get; set; }
    public int MaxBatchInputs { get; set; } = 128;
    public int MaxBatchTokens { get; set; } = 150_000;
    public int MaxInputTokens { get; set; } = 7_500;
    public string? Provider { get; set; }
    public string? ApiKey { get; set; }
    public string? BaseUrl { get; set; }
    public string? Model { get; set; }
    public int? Dimensions { get; set; }
    public bool? RequestDimensions { get; set; }
}

public sealed record ResolvedEmbeddingSettings(
    string Provider,
    bool IsMock,
    string? ApiKey,
    string? BaseUrl,
    string Model,
    int Dimensions,
    bool RequestDimensions)
{
    public static ResolvedEmbeddingSettings Resolve(AiOptions ai, EmbeddingOptions emb)
    {
        var dimensions = emb.Dimensions is > 0 ? emb.Dimensions.Value : ai.EmbeddingDimensions;
        if (dimensions <= 0) dimensions = 1536;

        var explicitProvider = emb.Provider?.Trim();
        var aiIsExplicitlyMock = ai.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase);
        var aiHasNoKey = string.IsNullOrWhiteSpace(ai.ApiKey);
        var hasExplicitEmbKey = !string.IsNullOrWhiteSpace(emb.ApiKey);

        // Preserve Mock determinism in automated tests (--Ai:Provider=Mock) unless a dedicated Embedding:ApiKey is supplied.
        var isMock = explicitProvider?.Equals("Mock", StringComparison.OrdinalIgnoreCase) == true
            || (aiIsExplicitlyMock && !hasExplicitEmbKey)
            || (string.IsNullOrWhiteSpace(explicitProvider) && aiHasNoKey && !hasExplicitEmbKey);
        if (isMock)
        {
            return new ResolvedEmbeddingSettings("Mock", true, null, null, "Mock", dimensions, false);
        }

        // Default live embeddings to OpenAI's cheapest model even when OCR/Chat uses Gemini or Ollama.
        var provider = string.IsNullOrWhiteSpace(explicitProvider) ? "OpenAI" : explicitProvider;
        var model = string.IsNullOrWhiteSpace(emb.Model)
            ? provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
                ? EmbeddingOptions.CheapestOpenAiModel
                : string.IsNullOrWhiteSpace(ai.EmbeddingModel) ? EmbeddingOptions.CheapestOpenAiModel : ai.EmbeddingModel
            : emb.Model.Trim();

        var matchesAiProvider = provider.Equals(ai.Provider, StringComparison.OrdinalIgnoreCase);
        var apiKey = !string.IsNullOrWhiteSpace(emb.ApiKey)
            ? emb.ApiKey.Trim()
            : matchesAiProvider ? ai.ApiKey?.Trim() : null;

        var baseUrl = !string.IsNullOrWhiteSpace(emb.BaseUrl)
            ? emb.BaseUrl.Trim()
            : matchesAiProvider ? ai.BaseUrl?.Trim() : null;

        var requestDims = emb.RequestDimensions ?? ai.RequestEmbeddingDimensions;
        return new ResolvedEmbeddingSettings(provider, false, apiKey, baseUrl, model, dimensions, requestDims);
    }
}
