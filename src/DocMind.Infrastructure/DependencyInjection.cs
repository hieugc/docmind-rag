using System.ClientModel;
using Amazon;
using Amazon.S3;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Ocr;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using DocMind.Infrastructure.Services;
using DocMind.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenAI;

namespace DocMind.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddDocMindServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var aiOptions = new AiOptions();
        configuration.GetSection(AiOptions.SectionName).Bind(aiOptions);
        services.Configure<AiOptions>(configuration.GetSection(AiOptions.SectionName));
        var embeddingOptions = new EmbeddingOptions();
        configuration.GetSection(EmbeddingOptions.SectionName).Bind(embeddingOptions);
        services.Configure<EmbeddingOptions>(configuration.GetSection(EmbeddingOptions.SectionName));
        services.Configure<AuthOptions>(configuration.GetSection(AuthOptions.SectionName));
        services.Configure<IngestionOptions>(configuration.GetSection(IngestionOptions.SectionName));
        services.Configure<ApiOptions>(configuration.GetSection(ApiOptions.SectionName));
        services.Configure<ObjectStorageOptions>(configuration.GetSection(ObjectStorageOptions.SectionName));
        services.Configure<OcrStorageOptions>(configuration.GetSection(OcrStorageOptions.SectionName));

        var ingestionOptions = new IngestionOptions();
        configuration.GetSection(IngestionOptions.SectionName).Bind(ingestionOptions);

        services.AddHttpContextAccessor();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext, HttpTenantContext>();
        services.AddSingleton<AuthTokenService>();
        services.AddScoped<IQuotaService, DbQuotaService>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISystemSettingsProvider, PostgresSystemSettingsProvider>();

        var connStr = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");

        services.AddSingleton<IPromptSource>(sp => new PostgresPromptSource(connStr,
            sp.GetRequiredService<TimeProvider>(), configuration.GetValue("Prompts:RefreshSeconds", 30),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PostgresPromptSource>>()));
        services.AddDbContext<DocMindDbContext>(options =>
            options.UseNpgsql(connStr, npgsql => npgsql.UseVector()));
        services.AddScoped<IDocumentStore, PostgresDocumentStore>();
        services.AddScoped<IOcrCacheStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IPageChunkStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IOcrUsageStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IDocumentTreeStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IDurableIngestionStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IStructuredTableStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IAdminOcrInspectorStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());

        var storage = configuration.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>() ?? new();
        if (storage.Provider.Equals("S3", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IAmazonS3>(_ =>
            {
                var config = new AmazonS3Config { ForcePathStyle = storage.ForcePathStyle };
                if (string.IsNullOrWhiteSpace(storage.ServiceUrl))
                    config.RegionEndpoint = RegionEndpoint.GetBySystemName(storage.Region);
                else
                {
                    config.ServiceURL = storage.ServiceUrl;
                    config.AuthenticationRegion = storage.Region;
                }
                return new AmazonS3Client(config);
            });
            services.AddSingleton<IObjectStorage, S3ObjectStorage>();
        }
        else if (storage.Provider.Equals("Local", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IObjectStorage, LocalFileObjectStorage>();
        }
        else
        {
            throw new InvalidOperationException("Storage:Provider must be Local or S3.");
        }

        services.AddSingleton<FileSystemOcrPageStorage>();
        services.AddSingleton<ObjectOcrPageStorage>();
        services.AddSingleton<IOcrPageStorage>(sp => sp.GetRequiredService<ObjectOcrPageStorage>());
        services.AddSingleton<IOcrPageDiagnosticsStore>(sp => sp.GetRequiredService<ObjectOcrPageStorage>());
        services.AddSingleton<IPdfStageStore, ObjectPdfStageStore>();
        services.AddSingleton<IIngestionLeaseRunner, IngestionLeaseRunner>();

        services.AddSingleton(new IngestionQueue(ingestionOptions.ChannelCapacity));
        services.AddHostedService<DurableIngestionWorker>();
        services.AddHostedService<DocumentTreeSummaryWorker>();

        services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
        services.AddSingleton<ILayoutDetector, OnnxDocLayoutDetector>();
        services.AddSingleton<IPdfPageRenderer, PopplerPdfRenderer>();
        services.AddSingleton<PdfEngineReadiness>();
        services.AddSingleton<IDocumentParser>(sp => new LayoutDecoupledPdfParser(
            sp.GetRequiredService<ILayoutDetector>(), sp.GetRequiredService<IOcrService>(),
            sp.GetRequiredService<IPdfPageRenderer>(), sp.GetRequiredService<PdfEngineReadiness>(),
            sp.GetRequiredService<IOcrPageStorage>(), sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<IngestionOptions>>(),
            sp.GetService<IOcrPageDiagnosticsStore>(),
            sp.GetService<ISystemSettingsProvider>(),
            sp.GetService<Microsoft.Extensions.Options.IOptions<AiOptions>>()));
        services.AddSingleton<DocxDocumentParser>();
        services.AddSingleton<IDocumentParser>(sp => sp.GetRequiredService<DocxDocumentParser>());
        services.AddSingleton<IDocumentParser, LegacyDocParser>();
        services.AddSingleton<IDocumentParser, XmlDocumentParser>();
        services.AddSingleton<IDocumentParser, SpreadsheetDocumentParser>();
        services.AddSingleton<IDocumentParser, ImageDocumentParser>();
        services.AddSingleton<ITextChunker, MarkdownAwareTextChunker>();
        services.AddScoped<DocumentIngestionService>();
        services.AddScoped<RagChatService>();
        services.AddScoped<IStructuredTableQueryService, StructuredTableQueryService>();
        services.AddScoped<RetrievalEvaluator>();
        services.AddSingleton<StudioAudioCache>();
        services.AddScoped<StudioService>();

        RegisterAiClients(services, aiOptions, embeddingOptions);

        var isMockAi = aiOptions.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(aiOptions.ApiKey);
        services.AddSingleton(new ChunkingPolicy(ingestionOptions.ChunkMaxChars, ingestionOptions.ChunkOverlapChars));
        services.AddScoped(sp => new PromptSession(sp.GetRequiredService<IPromptSource>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PromptSession>>(),
            isMockAi ? "Mock" : aiOptions.Provider, isMockAi ? "Mock" : aiOptions.ChatModel));
        services.AddScoped<IQueryRewriter>(sp => new QueryRewriter(sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<QueryRewriter>>(), isMockAi, sp.GetRequiredService<PromptSession>()));
        services.AddScoped<IGroundingJudge>(sp => new GroundingJudge(sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<GroundingJudge>>(), isMockAi, sp.GetRequiredService<PromptSession>()));
        services.AddScoped(sp => new DocumentTreeSummaryService(
            sp.GetRequiredService<IChatClient>(),
            sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
            isMockAi,
            sp.GetRequiredService<PromptSession>(),
            sp.GetService<EmbeddingPolicy>()));
        if (isMockAi)
        {
            services.AddSingleton<IOcrService, MockOcrService>();
        }
        else
        {
            services.AddSingleton<IOcrService>(sp => ActivatorUtilities.CreateInstance<VisionLlmOcrService>(sp, sp.GetRequiredKeyedService<IChatClient>("bounded-retry")));
        }

        var resolvedEmb = ResolvedEmbeddingSettings.Resolve(aiOptions, embeddingOptions);
        var modelSig = $"{resolvedEmb.Provider}:{resolvedEmb.Model}:{resolvedEmb.Dimensions}";
        var maxBatchInputs = Math.Clamp(embeddingOptions.MaxBatchInputs, 1, EmbeddingBatchExecutor.ApiMaxBatchInputs);
        var maxInputTokens = Math.Clamp(embeddingOptions.MaxInputTokens, 256, EmbeddingBatchExecutor.ApiMaxInputTokens);
        var maxBatchTokens = Math.Max(
            maxInputTokens,
            Math.Clamp(embeddingOptions.MaxBatchTokens, 1_000, EmbeddingBatchExecutor.ApiMaxBatchTokens));
        services.AddSingleton(new EmbeddingPolicy(
            embeddingOptions.ContextualPrefix,
            maxBatchInputs,
            maxBatchTokens,
            maxInputTokens,
            modelSig));
        services.AddSingleton(new RagContextPolicy(Math.Max(0, configuration.GetValue("Rag:FullContextMaxTokens", 40000))));
        var provider = configuration["Rerank:Provider"]?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(provider))
            provider = !string.IsNullOrWhiteSpace(configuration["Rerank:Endpoint"])
                ? "crossencoder"
                : configuration.GetValue<bool>("Rerank:Enabled") ? "llm" : "none";
        var timeoutMs = Math.Clamp(configuration.GetValue("Rerank:TimeoutMs", 2000), 100, 60000);
        if (provider == "crossencoder")
        {
            var api = configuration["Rerank:Api"]?.ToLowerInvariant() ?? "tei";
            var model = configuration["Rerank:Model"];
            var key = configuration["Rerank:ApiKey"];
            if (!Uri.TryCreate(configuration["Rerank:Endpoint"], UriKind.Absolute, out var endpoint)
                || endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo.Length > 0
                || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0
                || api is not ("tei" or "jina" or "cohere") || api != "tei" && string.IsNullOrWhiteSpace(model)
                || !string.IsNullOrEmpty(key) && endpoint.Scheme != "https" && !endpoint.IsLoopback)
                throw new InvalidOperationException("Invalid cross-encoder configuration.");
            services.AddHttpClient("CrossEncoder").ConfigurePrimaryHttpMessageHandler(
                () => new HttpClientHandler { AllowAutoRedirect = false });
            services.AddSingleton<IReranker>(sp => new HttpCrossEncoderReranker(
                sp.GetRequiredService<IHttpClientFactory>(), endpoint, api, model, key, timeoutMs));
        }
        else if (provider == "llm" && !isMockAi)
        {
            services.AddScoped<IReranker>(sp => new LlmReranker(sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
                sp.GetRequiredService<PromptSession>(), timeoutMs, logger: sp.GetService<Microsoft.Extensions.Logging.ILogger<LlmReranker>>()));
        }
        else if (provider is "none" or "llm") services.AddSingleton<IReranker, NoOpReranker>();
        else throw new InvalidOperationException("Unknown Rerank:Provider.");

        return services;
    }

    internal static void RegisterAiClients(IServiceCollection services, AiOptions ai, EmbeddingOptions? emb = null)
    {
        var resolvedEmb = ResolvedEmbeddingSettings.Resolve(ai, emb ?? new EmbeddingOptions());
        RegisterEmbeddingGenerator(services, resolvedEmb);

        if (ai.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(ai.ApiKey))
        {
            services.AddSingleton<IChatClient>(new MockChatClient());
            services.AddKeyedSingleton<IChatClient>("bounded-retry", (sp, _) => sp.GetRequiredService<IChatClient>());
            services.AddSingleton<IAudioSpeechSynthesizer>(new OpenAiAudioSynthesizer(null));
            return;
        }

        var clientOptions = CreateOpenAiClientOptions(ai.Provider, ai.BaseUrl);
        var isOpenAiNative = ai.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(ai.BaseUrl);

        var openAiClient = new OpenAIClient(new ApiKeyCredential(ai.ApiKey), clientOptions);
        // The four bounded application retries use a separate client with SDK retries disabled.
        var retryOptions = new OpenAIClientOptions { Endpoint = clientOptions.Endpoint, RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0) };
        var retryClient = new OpenAIClient(new ApiKeyCredential(ai.ApiKey), retryOptions);
        services.AddKeyedSingleton<IChatClient>("bounded-retry", (_, _) => retryClient.GetChatClient(ai.ChatModel).AsIChatClient());

        services.AddSingleton<IChatClient>(
            openAiClient.GetChatClient(ai.ChatModel).AsIChatClient());
        services.AddSingleton<IAudioSpeechSynthesizer>(
            new OpenAiAudioSynthesizer(isOpenAiNative ? openAiClient : null));
    }

    private static void RegisterEmbeddingGenerator(IServiceCollection services, ResolvedEmbeddingSettings emb)
    {
        if (emb.IsMock)
        {
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
                new MockEmbeddingGenerator(emb.Dimensions));
            return;
        }

        if (string.IsNullOrWhiteSpace(emb.ApiKey))
        {
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
                new UnavailableEmbeddingGenerator(
                    $"Embedding:ApiKey is required for embedding provider '{emb.Provider}' when Ai:Provider uses a different endpoint."));
            return;
        }

        var embClientOptions = CreateOpenAiClientOptions(emb.Provider, emb.BaseUrl);
        var embClient = new OpenAIClient(new ApiKeyCredential(emb.ApiKey), embClientOptions);
        var embeddings = embClient.GetEmbeddingClient(emb.Model).AsIEmbeddingGenerator();
        services.AddSingleton(emb.RequestDimensions
            ? new EmbeddingGeneratorBuilder<string, Embedding<float>>(embeddings)
                .ConfigureOptions(options => options.Dimensions ??= emb.Dimensions).Build()
            : embeddings);
    }

    private static OpenAIClientOptions CreateOpenAiClientOptions(string provider, string? baseUrl)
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
}
