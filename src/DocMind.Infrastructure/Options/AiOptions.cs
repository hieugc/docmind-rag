namespace DocMind.Infrastructure.Options;

public sealed class AiOptions
{
    public const string SectionName = "Ai";

    public string Provider { get; set; } = "Mock";
    public string? ApiKey { get; set; }
    public string? BaseUrl { get; set; }
    public string ChatModel { get; set; } = "gpt-6-luna";
    public string EmbeddingModel { get; set; } = "text-embedding-3-small";
    public int EmbeddingDimensions { get; set; } = 1536;
    public bool RequestEmbeddingDimensions { get; set; }
    public string? OcrEscalationProvider { get; set; }
    public string? OcrEscalationModel { get; set; }
    public bool LocalOnly { get; set; }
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

    /// <summary>
    /// Resolves a cross-family secondary cloud chat provider (<c>OpenAI ↔ Gemini</c>) for automatic failover
    /// on transient 429/5xx/timeout errors. Never fails over local/Ollama/Mock traffic or when <c>Ai:LocalOnly</c> is enabled.
    /// </summary>
    public static ResolvedChatSettings? ResolveChatFailover(
        AiOptions ai,
        ProvidersOptions? providers,
        ResolvedChatSettings primary)
    {
        if (ai.LocalOnly || primary.IsMock || providers is null)
            return null;

        string secondaryProvider;
        string defaultModel;
        if (primary.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            secondaryProvider = "Gemini";
            defaultModel = "gemini-3.5-flash-lite";
        }
        else if (primary.Provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase))
        {
            secondaryProvider = "OpenAI";
            defaultModel = "gpt-6-luna";
        }
        else
        {
            return null;
        }

        var entry = providers.Get(secondaryProvider);
        if (entry is null || string.IsNullOrWhiteSpace(entry.ApiKey))
            return null;

        var configuredModel = entry.PresetModels.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)) ?? defaultModel;
        var model = DeprecatedModelRemapper.Remap(configuredModel, secondaryProvider) ?? defaultModel;
        return new ResolvedChatSettings(
            secondaryProvider,
            IsMock: false,
            ApiKey: entry.ApiKey.Trim(),
            BaseUrl: string.IsNullOrWhiteSpace(entry.BaseUrl) ? null : entry.BaseUrl.Trim(),
            Model: model,
            ContextWindowTokens: primary.ContextWindowTokens,
            MaxOutputTokens: primary.MaxOutputTokens);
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

        var rawModel = FirstNonEmpty(
            explicitModel,
            matchesAiProvider ? ai.ChatModel : null,
            catalogEntry?.PresetModels.FirstOrDefault(),
            DefaultChatModel(provider)) ?? "gpt-6-luna";
        var model = DeprecatedModelRemapper.Remap(rawModel, provider) ?? rawModel;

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
        _ => "gpt-6-luna"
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

public static class DeprecatedModelRemapper
{
    public static bool IsDeprecated(string? model) => model?.Trim().ToLowerInvariant() is
        "gpt-4.1-mini" or "gpt-4.1" or "gpt-4o-mini" or "gemini-2.5-flash";

    public static string? Remap(string? model, string? provider = null)
    {
        if (string.IsNullOrWhiteSpace(model)) return model;
        var trimmed = model.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "gpt-4.1-mini" or "gpt-4.1" or "gpt-4o-mini" => "gpt-6-luna",
            "gemini-2.5-flash" => "gemini-3.5-flash-lite",
            _ => trimmed
        };
    }
}