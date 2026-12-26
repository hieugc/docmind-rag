using System.ClientModel;
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OpenAI;

namespace DocMind.Infrastructure.AI;

public enum AiRoutingRole
{
    Chat = 0,
    VisionOcr = 1,
    VisionOcrEscalation = 2
}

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
        var ollamaBaseUrl = ResolveOllamaBaseUrl(ai, chat, emb, providers);
        var (ollamaReachable, ollamaChatModels, ollamaEmbModels) = await ProbeOllamaCatalogAsync(ollamaBaseUrl, ct);

        var openAiKeyConfigured = HasChatKey("OpenAI", ai, chat, providers);
        var openAiEmbConfigured = openAiKeyConfigured || HasEmbeddingKey("OpenAI", emb, providers);
        var geminiKeyConfigured = HasChatKey("Gemini", ai, chat, providers);
        var geminiEmbConfigured = geminiKeyConfigured || HasEmbeddingKey("Gemini", emb, providers);

        var openAiChatPresets = MergeModels(providers.OpenAI.PresetModels, "gpt-6-luna", "gpt-4o-mini", "gpt-4.1-mini");
        var openAiEmbPresets = MergeModels(providers.OpenAI.EmbeddingModels, EmbeddingOptions.CheapestOpenAiModel, "text-embedding-3-large");
        var geminiChatPresets = MergeModels(providers.Gemini.PresetModels, "gemini-3.5-flash-lite", "gemini-3-flash-preview", "gemini-3.8-flash");
        var geminiEmbPresets = MergeModels(providers.Gemini.EmbeddingModels, "gemini-embedding-001", "text-embedding-004");

        var list = new List<ProviderCapabilityStatus>
        {
            new("Ollama", Configured: true, Reachable: ollamaReachable, BaseUrlHint: ollamaBaseUrl,
                Models: ollamaChatModels.Count > 0 ? ollamaChatModels : MergeModels(providers.Ollama.PresetModels, "docmind-benchmark-vision:latest", "qwen2.5-coder:7b", "qwen2.5:1.5b"),
                EmbeddingModels: ollamaEmbModels.Count > 0 ? ollamaEmbModels : MergeModels(providers.Ollama.EmbeddingModels, "qwen3-embedding:4b"),
                EmbeddingConfigured: true),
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

public sealed class AiModelRouter(
    IOptions<AiOptions> aiOptions,
    IOptions<ChatModelOptions> chatOptions,
    IOptions<EmbeddingOptions> embeddingOptions,
    IOptions<ProvidersOptions> providersOptions,
    ISystemSettingsProvider settingsProvider) : IDisposable
{
    private readonly ConcurrentDictionary<string, IChatClient> _chatClients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IEmbeddingGenerator<string, Embedding<float>>> _embeddingClients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OpenAIClient> _sdkClients = new(StringComparer.Ordinal);
    private readonly MockChatClient _mockChat = new();
    private readonly ConcurrentDictionary<int, MockEmbeddingGenerator> _mockEmbeddings = new();

    public async ValueTask<ResolvedChatSettings> ResolveRoleSettingsAsync(AiRoutingRole role, CancellationToken ct = default)
    {
        var effective = await settingsProvider.GetCurrentAsync(ct);
        var ai = aiOptions.Value;
        var providers = providersOptions.Value;
        return role switch
        {
            AiRoutingRole.VisionOcr => ResolvedChatSettings.ResolveOcr(ai, providers, effective.OcrProvider, effective.OcrModel),
            AiRoutingRole.VisionOcrEscalation => ResolvedChatSettings.ResolveOcrEscalation(ai, providers, effective.OcrProvider, effective.OcrModel),
            _ => ResolvedChatSettings.ResolveChat(
                ai,
                chatOptions.Value,
                providers,
                effective.ChatProvider,
                effective.ChatModel,
                effective.ChatContextWindowTokens,
                effective.ChatMaxOutputTokens)
        };
    }

    public async ValueTask<ResolvedEmbeddingSettings> ResolveEmbeddingSettingsAsync(CancellationToken ct = default)
    {
        var effective = await settingsProvider.GetCurrentAsync(ct);
        return ResolvedEmbeddingSettings.Resolve(
            aiOptions.Value,
            embeddingOptions.Value,
            providersOptions.Value,
            effective.EmbeddingProvider,
            effective.EmbeddingModel);
    }

    public async ValueTask<IChatClient> GetChatClientAsync(AiRoutingRole role, bool boundedNoSdkRetry, CancellationToken ct = default)
    {
        var resolved = await ResolveRoleSettingsAsync(role, ct);
        if (resolved.IsMock) return _mockChat;

        var sdkClient = GetOrCreateSdkClient(resolved.Provider, resolved.BaseUrl, resolved.ApiKey!, boundedNoSdkRetry);
        var cacheKey = $"{role}:{boundedNoSdkRetry}:{resolved.Provider}:{resolved.BaseUrl}:{resolved.Model}:{HashKey(resolved.ApiKey!)}";
        return _chatClients.GetOrAdd(cacheKey, _ => sdkClient.GetChatClient(resolved.Model).AsIChatClient());
    }

    public async ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(CancellationToken ct = default)
    {
        var resolved = await ResolveEmbeddingSettingsAsync(ct);
        if (resolved.IsMock)
            return _mockEmbeddings.GetOrAdd(resolved.Dimensions, dims => new MockEmbeddingGenerator(dims));

        if (string.IsNullOrWhiteSpace(resolved.ApiKey))
        {
            return new UnavailableEmbeddingGenerator(
                $"Embedding:ApiKey or Providers:{resolved.Provider}:ApiKey is required when OCR runs with {aiOptions.Value.Provider} and Embedding uses {resolved.Provider}.");
        }

        var cacheKey = $"{resolved.Provider}:{resolved.BaseUrl}:{resolved.Model}:{resolved.Dimensions}:{resolved.RequestDimensions}:{HashKey(resolved.ApiKey)}";
        return _embeddingClients.GetOrAdd(cacheKey, _ =>
        {
            var sdkClient = GetOrCreateSdkClient(resolved.Provider, resolved.BaseUrl, resolved.ApiKey, boundedNoSdkRetry: false);
            var raw = sdkClient.GetEmbeddingClient(resolved.Model).AsIEmbeddingGenerator();
            return resolved.RequestDimensions
                ? new EmbeddingGeneratorBuilder<string, Embedding<float>>(raw)
                    .ConfigureOptions(options => options.Dimensions ??= resolved.Dimensions)
                    .Build()
                : raw;
        });
    }

    public async ValueTask<OpenAIClient?> GetAudioOpenAiClientAsync(CancellationToken ct = default)
    {
        var eff = await settingsProvider.GetCurrentAsync(ct);
        var resolved = ResolvedChatSettings.ResolveChat(
            aiOptions.Value, chatOptions.Value, providersOptions.Value, eff.ChatProvider, eff.ChatModel);
        if (resolved.IsMock || !resolved.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(resolved.BaseUrl))
            return null;
        return GetOrCreateSdkClient(resolved.Provider, resolved.BaseUrl, resolved.ApiKey!, boundedNoSdkRetry: false);
    }

    private OpenAIClient GetOrCreateSdkClient(string provider, string? baseUrl, string apiKey, bool boundedNoSdkRetry)
    {
        var key = $"{provider}:{baseUrl}:{boundedNoSdkRetry}:{HashKey(apiKey)}";
        return _sdkClients.GetOrAdd(key, _ =>
        {
            var clientOptions = CreateOpenAiClientOptions(provider, baseUrl);
            if (boundedNoSdkRetry)
                clientOptions.RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0);
            return new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
        });
    }

    internal static OpenAIClientOptions CreateOpenAiClientOptions(string provider, string? baseUrl)
    {
        var options = new OpenAIClientOptions();
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            options.Endpoint = new Uri(baseUrl);
        }
        else if (provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase))
        {
            options.Endpoint = new Uri("https://generativelanguage.googleapis.com/v1beta/openai/");
        }
        else if (provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase))
        {
            options.Endpoint = new Uri("http://localhost:11434/v1");
        }
        return options;
    }

    private static string HashKey(string apiKey)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)))[..12];

    public void Dispose() => _mockChat.Dispose();
}

public sealed class DynamicAiRoleChatClient(
    AiModelRouter router,
    AiRoutingRole role,
    bool boundedNoSdkRetry) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inner = await router.GetChatClientAsync(role, boundedNoSdkRetry, cancellationToken);
        return await inner.GetResponseAsync(messages, options, cancellationToken);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var inner = await router.GetChatClientAsync(role, boundedNoSdkRetry, cancellationToken);
        await foreach (var update in inner.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(AiModelRouter) ? router : null;

    public void Dispose() { }
}

public sealed class DynamicAiEmbeddingGenerator(AiModelRouter router) : IEmbeddingGenerator<string, Embedding<float>>
{
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inner = await router.GetEmbeddingGeneratorAsync(cancellationToken);
        return await inner.GenerateAsync(values, options, cancellationToken);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(AiModelRouter) ? router : null;

    public void Dispose() { }
}

public sealed class RouterOcrEscalationResolver(AiModelRouter router) : IOcrEscalationResolver
{
    public async ValueTask<(IChatClient Client, string Provider, string Model)?> TryResolveAsync(
        string primaryProvider, string primaryModel, CancellationToken ct = default)
    {
        var resolved = await router.ResolveRoleSettingsAsync(AiRoutingRole.VisionOcrEscalation, ct);
        if (resolved.IsMock) return null;
        if (string.Equals(resolved.Provider, primaryProvider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(resolved.Model, primaryModel, StringComparison.OrdinalIgnoreCase))
            return null;
        var client = await router.GetChatClientAsync(AiRoutingRole.VisionOcrEscalation, boundedNoSdkRetry: true, ct);
        return (client, resolved.Provider, resolved.Model);
    }
}
