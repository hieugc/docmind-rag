using System.ClientModel;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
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
        LocalEndpointGuard.EnsureAllowedProvider(aiOptions.Value.LocalOnly, role.ToString(), resolved.Provider, resolved.IsMock, resolved.BaseUrl);

        var sdkClient = GetOrCreateSdkClient(resolved.Provider, resolved.BaseUrl, resolved.ApiKey!, boundedNoSdkRetry);
        var cacheKey = $"{role}:{boundedNoSdkRetry}:{resolved.Provider}:{resolved.BaseUrl}:{resolved.Model}:{HashKey(resolved.ApiKey!)}";
        return _chatClients.GetOrAdd(cacheKey, _ => sdkClient.GetChatClient(resolved.Model).AsIChatClient());
    }

    public async ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(CancellationToken ct = default)
    {
        return GetEmbeddingGenerator(await ResolveEmbeddingSettingsAsync(ct));
    }

    internal IEmbeddingGenerator<string, Embedding<float>> GetEmbeddingGenerator(ResolvedEmbeddingSettings resolved)
    {
        if (resolved.IsMock)
            return _mockEmbeddings.GetOrAdd(resolved.Dimensions, dims => new MockEmbeddingGenerator(dims));
        LocalEndpointGuard.EnsureAllowedProvider(aiOptions.Value.LocalOnly, "Embedding", resolved.Provider, resolved.IsMock, resolved.BaseUrl);

        if (string.IsNullOrWhiteSpace(resolved.ApiKey))
        {
            return new UnavailableEmbeddingGenerator(
                $"Embedding:ApiKey or Providers:{resolved.Provider}:ApiKey is required when OCR runs with {aiOptions.Value.Provider} and Embedding uses {resolved.Provider}.");
        }

        var cacheKey = $"{resolved.Provider}:{resolved.BaseUrl}:{resolved.Model}:{resolved.Dimensions}:{resolved.RequestDimensions}:{HashKey(resolved.ApiKey)}";
        return _embeddingClients.GetOrAdd(cacheKey, _ =>
        {
            var sdkClient = GetOrCreateSdkClient(resolved.Provider, resolved.BaseUrl, resolved.ApiKey, boundedNoSdkRetry: true);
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
        if (aiOptions.Value.LocalOnly)
            return null;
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
