namespace DocMind.Infrastructure.Options;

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
    public bool CacheEnabled { get; set; } = true;
    public int CacheTtlDays { get; set; } = 30;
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
    public static ResolvedEmbeddingSettings Resolve(
        AiOptions ai,
        EmbeddingOptions emb,
        ProvidersOptions? providers = null,
        string? overrideProvider = null,
        string? overrideModel = null)
    {
        var dimensions = emb.Dimensions is > 0 ? emb.Dimensions.Value : ai.EmbeddingDimensions;
        if (dimensions <= 0) dimensions = 1536;

        var effectiveOverrideProvider = overrideProvider?.Trim();
        var effectiveOverrideModel = overrideModel?.Trim();
        var hasOverride = !string.IsNullOrWhiteSpace(effectiveOverrideProvider) || !string.IsNullOrWhiteSpace(effectiveOverrideModel);

        var explicitProvider = !string.IsNullOrWhiteSpace(effectiveOverrideProvider)
            ? effectiveOverrideProvider
            : emb.Provider?.Trim();
        var aiIsExplicitlyMock = ai.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase);

        var provider = string.IsNullOrWhiteSpace(explicitProvider)
            ? "OpenAI"
            : ResolvedChatSettings.CanonicalProviderName(explicitProvider);

        var matchesAiProvider = provider.Equals(ai.Provider, StringComparison.OrdinalIgnoreCase);
        var matchesEmbConfigProvider = string.IsNullOrWhiteSpace(emb.Provider)
            ? provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
            : provider.Equals(emb.Provider, StringComparison.OrdinalIgnoreCase);

        var catalogEntry = providers?.Get(provider);
        var apiKey = !string.IsNullOrWhiteSpace(emb.ApiKey) && matchesEmbConfigProvider
            ? emb.ApiKey.Trim()
            : !string.IsNullOrWhiteSpace(catalogEntry?.ApiKey)
                ? catalogEntry.ApiKey.Trim()
                : matchesAiProvider && !string.IsNullOrWhiteSpace(ai.ApiKey)
                    ? ai.ApiKey.Trim()
                    : provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase) && hasOverride
                        ? "ollama"
                        : null;

        var aiHasNoKey = string.IsNullOrWhiteSpace(ai.ApiKey);
        var hasConfiguredKey = !string.IsNullOrWhiteSpace(apiKey);
        var isMock = provider.Equals("Mock", StringComparison.OrdinalIgnoreCase)
            || (!hasOverride && aiIsExplicitlyMock && string.IsNullOrWhiteSpace(emb.ApiKey) && string.IsNullOrWhiteSpace(catalogEntry?.ApiKey))
            || (!hasOverride && string.IsNullOrWhiteSpace(explicitProvider) && aiHasNoKey && !hasConfiguredKey);

        if (isMock)
            return new ResolvedEmbeddingSettings("Mock", true, null, null, "Mock", dimensions, false);

        var model = !string.IsNullOrWhiteSpace(effectiveOverrideModel)
            ? effectiveOverrideModel
            : !string.IsNullOrWhiteSpace(emb.Model) && matchesEmbConfigProvider
                ? emb.Model.Trim()
                : provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
                    ? EmbeddingOptions.CheapestOpenAiModel
                    : provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase)
                        ? "gemini-embedding-001"
                        : provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase)
                            ? "qwen3-embedding:4b"
                            : string.IsNullOrWhiteSpace(ai.EmbeddingModel) ? EmbeddingOptions.CheapestOpenAiModel : ai.EmbeddingModel;

        var baseUrl = !string.IsNullOrWhiteSpace(emb.BaseUrl) && matchesEmbConfigProvider
            ? emb.BaseUrl.Trim()
            : !string.IsNullOrWhiteSpace(catalogEntry?.BaseUrl)
                ? catalogEntry.BaseUrl.Trim()
                : matchesAiProvider && !string.IsNullOrWhiteSpace(ai.BaseUrl)
                    ? ai.BaseUrl.Trim()
                    : ResolvedChatSettings.DefaultBaseUrl(provider);

        var requestDims = emb.RequestDimensions ?? ai.RequestEmbeddingDimensions;
        if (!provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) || !model.Equals(EmbeddingOptions.CheapestOpenAiModel, StringComparison.OrdinalIgnoreCase))
            requestDims = true;

        return new ResolvedEmbeddingSettings(provider, false, apiKey, baseUrl, model, dimensions, requestDims);
    }
}
