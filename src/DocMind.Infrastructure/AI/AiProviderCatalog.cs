using System.Net.Http.Json;
using System.Text.Json.Serialization;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.AI;

public sealed class AiProviderCatalog(
    IOptions<AiOptions> aiOptions,
    IOptions<ChatModelOptions> chatOptions,
    IOptions<EmbeddingOptions> embeddingOptions,
    IOptions<ProvidersOptions> providersOptions,
    IHttpClientFactory? httpClientFactory = null) : IAiProviderCatalog
{
    public async Task<SystemSettingsCapabilities> GetCapabilitiesAsync(CancellationToken ct = default)
    {
        var ai = aiOptions.Value;
        var chat = chatOptions.Value;
        var emb = embeddingOptions.Value;
        var providers = providersOptions.Value;
        var localOnly = ai.LocalOnly;
        var ollamaBaseUrl = ResolveOllamaBaseUrl(ai, chat, emb, providers);
        var ollamaAllowed = !localOnly || LocalEndpointGuard.IsAllowedLocalUri(ollamaBaseUrl);
        var (ollamaReachable, ollamaChatModels, ollamaEmbModels) = ollamaAllowed
            ? await ProbeOllamaCatalogAsync(ollamaBaseUrl, ct)
            : (false, Array.Empty<string>(), Array.Empty<string>());

        var openAiAllowed = !localOnly || LocalEndpointGuard.IsAllowedLocalUri(providers.OpenAI.BaseUrl ?? (ai.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) ? ai.BaseUrl : null));
        var geminiAllowed = !localOnly || LocalEndpointGuard.IsAllowedLocalUri(providers.Gemini.BaseUrl ?? (ai.Provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase) ? ai.BaseUrl : null));

        var openAiKeyConfigured = openAiAllowed && HasChatKey("OpenAI", ai, chat, providers);
        var openAiEmbConfigured = openAiAllowed && (openAiKeyConfigured || HasEmbeddingKey("OpenAI", emb, providers));
        var geminiKeyConfigured = geminiAllowed && HasChatKey("Gemini", ai, chat, providers);
        var geminiEmbConfigured = geminiAllowed && (geminiKeyConfigured || HasEmbeddingKey("Gemini", emb, providers));

        var openAiChatPresets = MergeModels(providers.OpenAI.PresetModels, "gpt-6-luna", "gpt-4o-mini", "gpt-4.1-mini");
        var openAiEmbPresets = MergeModels(providers.OpenAI.EmbeddingModels, EmbeddingOptions.CheapestOpenAiModel, "text-embedding-3-large");
        var geminiChatPresets = MergeModels(providers.Gemini.PresetModels, "gemini-3.5-flash-lite", "gemini-3-flash-preview", "gemini-3.8-flash");
        var geminiEmbPresets = MergeModels(providers.Gemini.EmbeddingModels, "gemini-embedding-001", "text-embedding-004");

        var list = new List<ProviderCapabilityStatus>
        {
            new("Ollama", Configured: ollamaAllowed, Reachable: ollamaReachable, BaseUrlHint: ollamaBaseUrl,
                Models: ollamaChatModels.Count > 0 ? ollamaChatModels : MergeModels(providers.Ollama.PresetModels, "docmind-benchmark-vision:latest", "qwen2.5-coder:7b", "qwen2.5:1.5b"),
                EmbeddingModels: ollamaEmbModels.Count > 0 ? ollamaEmbModels : MergeModels(providers.Ollama.EmbeddingModels, "qwen3-embedding:4b"),
                EmbeddingConfigured: ollamaAllowed),
            new("Gemini", Configured: geminiKeyConfigured, Reachable: geminiKeyConfigured, BaseUrlHint: "generativelanguage.googleapis.com",
                Models: geminiChatPresets, EmbeddingModels: geminiEmbPresets, EmbeddingConfigured: geminiEmbConfigured),
            new("OpenAI", Configured: openAiKeyConfigured, Reachable: openAiKeyConfigured, BaseUrlHint: "api.openai.com",
                Models: openAiChatPresets, EmbeddingModels: openAiEmbPresets, EmbeddingConfigured: openAiEmbConfigured),
            new("Mock", Configured: true, Reachable: true, BaseUrlHint: "deterministic-in-process",
                Models: ["Mock"], EmbeddingModels: ["Mock"], EmbeddingConfigured: true)
        };

        return new SystemSettingsCapabilities(list, RequiredEmbeddingDimensions: 1536);
    }

    private async Task<(bool Reachable, IReadOnlyList<string> ChatModels, IReadOnlyList<string> EmbModels)> ProbeOllamaCatalogAsync(
        string? ollamaBaseUrl, CancellationToken ct)
    {
        if (httpClientFactory is null || string.IsNullOrWhiteSpace(ollamaBaseUrl)
            || !Uri.TryCreate(ollamaBaseUrl, UriKind.Absolute, out var apiUri)
            || apiUri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(apiUri.UserInfo))
        {
            return (false, [], []);
        }

        if (!apiUri.IsLoopback && string.IsNullOrWhiteSpace(providersOptions.Value.Ollama.BaseUrl))
            return (false, [], []);

        var tagsUri = new UriBuilder(apiUri) { Path = "/api/tags", Query = "", Fragment = "" }.Uri;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(1200));
            var client = httpClientFactory.CreateClient("ProviderCatalog");
            using var response = await client.GetAsync(tagsUri, timeout.Token);
            if (!response.IsSuccessStatusCode) return (false, [], []);
            var payload = await response.Content.ReadFromJsonAsync<OllamaTagsPayload>(cancellationToken: timeout.Token);
            var names = payload?.Models?.Select(m => m.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Cast<string>().Distinct().ToArray() ?? [];
            var emb = names.Where(n => n.Contains("embed", StringComparison.OrdinalIgnoreCase)).ToArray();
            var chat = names.Where(n => !n.Contains("embed", StringComparison.OrdinalIgnoreCase)).ToArray();
            return (true, chat.Length > 0 ? chat : names, emb);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return (false, [], []);
        }
    }

    private static bool HasChatKey(string provider, AiOptions ai, ChatModelOptions chat, ProvidersOptions providers)
    {
        if (!string.IsNullOrWhiteSpace(providers.Get(provider)?.ApiKey)) return true;
        if (provider.Equals(ai.Provider, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(ai.ApiKey)) return true;
        return provider.Equals(chat.Provider, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(chat.ApiKey);
    }

    private static bool HasEmbeddingKey(string provider, EmbeddingOptions emb, ProvidersOptions providers)
    {
        if (!string.IsNullOrWhiteSpace(providers.Get(provider)?.ApiKey)) return true;
        var embProvider = string.IsNullOrWhiteSpace(emb.Provider) ? "OpenAI" : emb.Provider;
        return provider.Equals(embProvider, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(emb.ApiKey);
    }

    private static string? ResolveOllamaBaseUrl(AiOptions ai, ChatModelOptions chat, EmbeddingOptions emb, ProvidersOptions providers)
    {
        if (!string.IsNullOrWhiteSpace(providers.Ollama.BaseUrl)) return providers.Ollama.BaseUrl.Trim();
        if (ai.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(ai.BaseUrl)) return ai.BaseUrl.Trim();
        if (string.Equals(chat.Provider, "Ollama", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(chat.BaseUrl)) return chat.BaseUrl.Trim();
        if (string.Equals(emb.Provider, "Ollama", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(emb.BaseUrl)) return emb.BaseUrl.Trim();
        return "http://localhost:11434/v1";
    }

    private static string[] MergeModels(IEnumerable<string> configured, params string[] defaults)
        => configured.Concat(defaults)
            .Select(m => m?.Trim())
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private sealed record OllamaTagsPayload([property: JsonPropertyName("models")] List<OllamaTagItem>? Models);
    private sealed record OllamaTagItem([property: JsonPropertyName("name")] string? Name);
}
