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
    public string? OcrEscalationProvider { get; set; }
    public string? OcrEscalationModel { get; set; }
}

public sealed class ChatModelOptions
{
    public const string SectionName = "Chat";

    public string? Provider { get; set; }
    public string? ApiKey { get; set; }
    public string? BaseUrl { get; set; }
    public string? Model { get; set; }
    public int ContextWindowTokens { get; set; }
    public int? MaxOutputTokens { get; set; }
}

public sealed class ProviderEntryOptions
{
    public string? ApiKey { get; set; }
    public string? BaseUrl { get; set; }
    public string[] PresetModels { get; set; } = [];
    public string[] EmbeddingModels { get; set; } = [];
}

public sealed class ProvidersOptions
{
    public const string SectionName = "Providers";

    public ProviderEntryOptions OpenAI { get; set; } = new();
    public ProviderEntryOptions Gemini { get; set; } = new();
    public ProviderEntryOptions Ollama { get; set; } = new();

    public ProviderEntryOptions? Get(string? provider) => provider?.Trim().ToLowerInvariant() switch
    {
        "openai" => OpenAI,
        "gemini" => Gemini,
        "ollama" => Ollama,
        _ => null
    };
}

public sealed class RagOptions
{
    public const string SectionName = "Rag";

    public int FullContextMaxTokens { get; set; } = 40000;
    public int? ChatMaxOutputTokens { get; set; }
    public int QueryRewriteMaxOutputTokens { get; set; } = 250;
    public int TreeSummaryMaxOutputTokens { get; set; } = 300;
    public int GroundingJudgeMaxOutputTokens { get; set; } = 1400;
    public int EvaluationMaxOutputTokens { get; set; } = 1200;
    public int QueryRewriteTimeoutMs { get; set; } = 8000;
    public bool EnableQueryRewrite { get; set; } = true;
    public int EvaluationAnswerTimeoutMs { get; set; } = 60000;
    public int GroundingJudgeTimeoutMs { get; set; } = 45000;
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

public sealed record ResolvedChatSettings(
    string Provider,
    bool IsMock,
    string? ApiKey,
    string? BaseUrl,
    string Model,
    int ContextWindowTokens,
    int? MaxOutputTokens)
{
    public static ResolvedChatSettings ResolveOcr(
        AiOptions ai,
        ProvidersOptions? providers = null,
        string? overrideProvider = null,
        string? overrideModel = null)
    {
        var hasOverride = !string.IsNullOrWhiteSpace(overrideProvider) || !string.IsNullOrWhiteSpace(overrideModel);
        // Keep baseline ai intact so ResolveCore only reuses ai.ApiKey/ai.BaseUrl when the active OCR provider matches ai.Provider.
        return ResolveCore(
            ai,
            explicitProvider: overrideProvider?.Trim(),
            explicitModel: overrideModel?.Trim(),
            explicitApiKey: null,
            explicitBaseUrl: null,
            contextWindowTokens: 0,
            maxOutputTokens: null,
            providers,
            allowOverrideOutOfMock: hasOverride);
    }

    public static ResolvedChatSettings ResolveOcrEscalation(
        AiOptions ai,
        ProvidersOptions? providers = null,
        string? primaryProvider = null,
        string? primaryModel = null)
    {
        var escProviderRaw = ai.OcrEscalationProvider?.Trim();
        var escModelRaw = ai.OcrEscalationModel?.Trim();
        if (string.IsNullOrWhiteSpace(escProviderRaw) && string.IsNullOrWhiteSpace(escModelRaw))
            return new ResolvedChatSettings("Mock", true, null, null, "Mock", 0, null);

        var effectivePrimary = string.IsNullOrWhiteSpace(primaryProvider) ? ai.Provider : primaryProvider;
        var targetProvider = string.IsNullOrWhiteSpace(escProviderRaw) ? effectivePrimary : escProviderRaw;
        var resolved = ResolveCore(
            ai,
            explicitProvider: targetProvider,
            explicitModel: escModelRaw,
            explicitApiKey: null,
            explicitBaseUrl: null,
            contextWindowTokens: 0,
            maxOutputTokens: null,
            providers,
            allowOverrideOutOfMock: true);

        if (resolved.IsMock) return resolved;

        var activePrimary = ResolveOcr(ai, providers, primaryProvider, primaryModel);
        if (!activePrimary.IsMock
            && string.Equals(resolved.Provider, activePrimary.Provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(resolved.Model, activePrimary.Model, StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedChatSettings("Mock", true, null, null, "Mock", 0, null);
        }

        return resolved;
    }

    public static ResolvedChatSettings ResolveChat(
        AiOptions ai,
        ChatModelOptions chat,
        ProvidersOptions? providers = null,
        string? overrideProvider = null,
        string? overrideModel = null,
        int? overrideContextWindow = null,
        int? overrideMaxOutputTokens = null)
    {
        var effectiveProvider = !string.IsNullOrWhiteSpace(overrideProvider) ? overrideProvider.Trim() : chat.Provider?.Trim();
        var effectiveModel = !string.IsNullOrWhiteSpace(overrideModel) ? overrideModel.Trim() : chat.Model?.Trim();
        var hasOverride = !string.IsNullOrWhiteSpace(effectiveProvider) || !string.IsNullOrWhiteSpace(effectiveModel);
        var resolvedProvider = string.IsNullOrWhiteSpace(effectiveProvider)
            ? (string.IsNullOrWhiteSpace(ai.Provider) ? "Mock" : CanonicalProviderName(ai.Provider))
            : CanonicalProviderName(effectiveProvider);
        var matchesChatConfig = string.IsNullOrWhiteSpace(chat.Provider)
            ? string.IsNullOrWhiteSpace(overrideProvider)
            : resolvedProvider.Equals(CanonicalProviderName(chat.Provider), StringComparison.OrdinalIgnoreCase);

        return ResolveCore(
            ai,
            effectiveProvider,
            effectiveModel,
            matchesChatConfig ? chat.ApiKey : null,
            matchesChatConfig ? chat.BaseUrl : null,
            overrideContextWindow ?? chat.ContextWindowTokens,
            overrideMaxOutputTokens ?? chat.MaxOutputTokens,
            providers,
            allowOverrideOutOfMock: hasOverride);
    }

    private static ResolvedChatSettings ResolveCore(
        AiOptions ai,
        string? explicitProvider,
        string? explicitModel,
        string? explicitApiKey,
        string? explicitBaseUrl,
        int contextWindowTokens,
        int? maxOutputTokens,
        ProvidersOptions? providers,
        bool allowOverrideOutOfMock)
    {
        var providerRaw = !string.IsNullOrWhiteSpace(explicitProvider) ? explicitProvider.Trim() : ai.Provider;
        var provider = string.IsNullOrWhiteSpace(providerRaw) ? "Mock" : CanonicalProviderName(providerRaw);

        if (provider.Equals("Mock", StringComparison.OrdinalIgnoreCase))
            return new ResolvedChatSettings("Mock", true, null, null, "Mock", Math.Max(0, contextWindowTokens), maxOutputTokens);

        var matchesAiProvider = provider.Equals(ai.Provider, StringComparison.OrdinalIgnoreCase);
        var catalogEntry = providers?.Get(provider);

        var apiKey = FirstNonEmpty(
            explicitApiKey,
            matchesAiProvider ? ai.ApiKey : null,
            catalogEntry?.ApiKey,
            provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase) && allowOverrideOutOfMock ? "ollama" : null);

        var baseUrl = FirstNonEmpty(
            explicitBaseUrl,
            matchesAiProvider ? ai.BaseUrl : null,
            catalogEntry?.BaseUrl,
            DefaultBaseUrl(provider));

        var model = FirstNonEmpty(
            explicitModel,
            matchesAiProvider ? ai.ChatModel : null,
            catalogEntry?.PresetModels.FirstOrDefault(),
            DefaultChatModel(provider)) ?? "gpt-4o-mini";

        var aiIsExplicitlyMock = ai.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase) && !allowOverrideOutOfMock;
        var isMock = aiIsExplicitlyMock || string.IsNullOrWhiteSpace(apiKey);
        if (isMock)
            return new ResolvedChatSettings("Mock", true, null, null, "Mock", Math.Max(0, contextWindowTokens), maxOutputTokens);

        return new ResolvedChatSettings(
            provider,
            false,
            apiKey,
            baseUrl,
            model,
            Math.Max(0, contextWindowTokens),
            maxOutputTokens);
    }

    internal static string CanonicalProviderName(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "openai" => "OpenAI",
        "gemini" => "Gemini",
        "ollama" => "Ollama",
        "mock" => "Mock",
        _ => raw.Trim()
    };

    internal static string? DefaultBaseUrl(string provider) => provider.ToLowerInvariant() switch
    {
        "gemini" => "https://generativelanguage.googleapis.com/v1beta/openai/",
        "ollama" => "http://localhost:11434/v1",
        _ => null
    };

    private static string DefaultChatModel(string provider) => provider.ToLowerInvariant() switch
    {
        "gemini" => "gemini-3.5-flash-lite",
        "ollama" => "qwen2.5-coder:7b",
        "openai" => "gpt-6-luna",
        _ => "gpt-4o-mini"
    };

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return null;
    }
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