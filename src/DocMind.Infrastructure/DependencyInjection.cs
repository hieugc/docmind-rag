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
using DocMind.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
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
        var chatOptions = new ChatModelOptions();
        configuration.GetSection(ChatModelOptions.SectionName).Bind(chatOptions);
        services.Configure<ChatModelOptions>(configuration.GetSection(ChatModelOptions.SectionName));
        var providersOptions = new ProvidersOptions();
        configuration.GetSection(ProvidersOptions.SectionName).Bind(providersOptions);
        services.Configure<ProvidersOptions>(configuration.GetSection(ProvidersOptions.SectionName));
        var ragOptions = new RagOptions();
        configuration.GetSection(RagOptions.SectionName).Bind(ragOptions);
        services.Configure<RagOptions>(configuration.GetSection(RagOptions.SectionName));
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
        var apiOptions = new ApiOptions();
        configuration.GetSection(ApiOptions.SectionName).Bind(apiOptions);
        services.AddSingleton(new UploadSizeBudget(Math.Clamp(apiOptions.MaxUploadBytes, 1024L, 512L * 1024 * 1024)));

        services.AddHttpClient("ProviderCatalog").ConfigurePrimaryHttpMessageHandler(
            () => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient("ExternalSync").ConfigurePrimaryHttpMessageHandler(
            () => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpContextAccessor();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<HttpTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<HttpTenantContext>());
        services.AddScoped<IAccessContext>(sp => sp.GetRequiredService<HttpTenantContext>());
        services.AddSingleton<IAdminDocumentAccess, AdminDocumentAccess>();
        services.AddSingleton<AuthTokenService>();
        services.AddScoped<IQuotaService, DbQuotaService>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAiProviderCatalog, AiProviderCatalog>();
        services.AddSingleton<ISystemSettingsProvider, PostgresSystemSettingsProvider>();
        services.AddSingleton<AiModelRouter>();

        var rawConnStr = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");
        var connStr = ApplySafePoolDefaults(rawConnStr, configuration.GetValue<int?>("Database:MaxPoolSize"));

        services.AddSingleton<IPromptSource>(sp => new PostgresPromptSource(connStr,
            sp.GetRequiredService<TimeProvider>(), configuration.GetValue("Prompts:RefreshSeconds", 30),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PostgresPromptSource>>()));
        services.AddDbContext<DocMindDbContext>(options =>
            options.UseNpgsql(connStr, npgsql => npgsql.UseVector()));
        services.AddScoped<IDocumentStore, PostgresDocumentStore>();
        services.AddScoped<IChatFeedbackStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IOcrCacheStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IEmbeddingCacheStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IPageChunkStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IOcrUsageStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IAccountUsageStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IAccountLifecycleStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IDocumentTreeStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IDurableIngestionStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IStructuredTableStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IAdminOcrInspectorStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IEntityIndexStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IExternalSyncStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<ITenantPolicyStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IAdminAuditStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddScoped<IOcrCorrectionStore>(sp => (PostgresDocumentStore)sp.GetRequiredService<IDocumentStore>());
        services.AddSingleton<IDnsHostResolver, SystemDnsHostResolver>();
        services.AddSingleton<IExternalUrlFetcher, SafeExternalHttpFetcher>();
        services.AddScoped<ExternalUrlSyncService>();
        services.AddScoped<IReembedService, InPlaceReembedService>();

        var storage = configuration.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>() ?? new();
        if (storage.Provider.Equals("S3", StringComparison.OrdinalIgnoreCase))
        {
            LocalEndpointGuard.EnsureAllowedEndpoint(aiOptions.LocalOnly, "Storage (S3)", storage.ServiceUrl);
            services.AddSingleton<IAmazonS3>(_ =>
            {
                var config = new AmazonS3Config { ForcePathStyle = storage.ForcePathStyle };
                if (storage.DisablePayloadSigning)
                {
                    config.RequestChecksumCalculation = Amazon.Runtime.RequestChecksumCalculation.WHEN_REQUIRED;
                    config.ResponseChecksumValidation = Amazon.Runtime.ResponseChecksumValidation.WHEN_REQUIRED;
                }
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

        services.AddSingleton<IObjectStorageReadiness>(sp => (IObjectStorageReadiness)sp.GetRequiredService<IObjectStorage>());

        services.AddSingleton<FileSystemOcrPageStorage>();
        services.AddSingleton<ObjectOcrPageStorage>();
        services.AddSingleton<IOcrPageStorage>(sp => sp.GetRequiredService<ObjectOcrPageStorage>());
        services.AddSingleton<IOcrPageDiagnosticsStore>(sp => sp.GetRequiredService<ObjectOcrPageStorage>());
        services.AddSingleton<IPdfStageStore, ObjectPdfStageStore>();
        services.AddSingleton<IIngestionLeaseRunner, IngestionLeaseRunner>();

        var workersEnabled = configuration.GetValue("Workers:Enabled", true);
        services.AddSingleton(new IngestionQueue(ingestionOptions.ChannelCapacity));
        if (workersEnabled)
        {
            services.AddHostedService<DurableIngestionWorker>();
            services.AddHostedService<DocumentTreeSummaryWorker>();
            services.AddHostedService<ExpiredAccountCleanupWorker>();
            services.AddHostedService<ExternalSyncWorker>();
        }

        services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
        services.AddSingleton<ILayoutDetector, OnnxDocLayoutDetector>();
        services.AddSingleton<IPdfPageRenderer, PopplerPdfRenderer>();
        services.AddSingleton<IVisualCodeDecoder, SkiaZxingVisualCodeDecoder>();
        services.AddSingleton(sp => new LayoutDecoupledPdfParser(
            sp.GetRequiredService<ILayoutDetector>(), sp.GetRequiredService<IOcrService>(),
            sp.GetRequiredService<IPdfPageRenderer>(), sp.GetRequiredService<PdfEngineReadiness>(),
            sp.GetRequiredService<IOcrPageStorage>(), sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<IngestionOptions>>(),
            sp.GetService<IOcrPageDiagnosticsStore>(),
            sp.GetService<ISystemSettingsProvider>(),
            sp.GetService<Microsoft.Extensions.Options.IOptions<AiOptions>>(),
            sp.GetService<IServiceScopeFactory>(),
            sp.GetService<IVisualCodeDecoder>()));
        services.AddSingleton(sp => new FullPagePdfParser(
            sp.GetRequiredService<IOcrService>(),
            sp.GetRequiredService<IPdfPageRenderer>(),
            sp.GetRequiredService<PdfEngineReadiness>(),
            sp.GetRequiredService<IOcrPageStorage>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<IngestionOptions>>(),
            sp.GetService<IOcrPageDiagnosticsStore>(),
            sp.GetService<ISystemSettingsProvider>(),
            sp.GetService<Microsoft.Extensions.Options.IOptions<AiOptions>>(),
            sp.GetService<IServiceScopeFactory>(),
            sp.GetService<IVisualCodeDecoder>()));
        services.AddSingleton(sp => new PdfEngineReadiness(
            sp.GetService<ILayoutDetector>(),
            sp.GetRequiredService<IOcrService>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AiOptions>>(),
            sp.GetService<Microsoft.Extensions.Options.IOptions<EmbeddingOptions>>(),
            sp.GetService<Microsoft.Extensions.Options.IOptions<ProvidersOptions>>(),
            sp.GetService<ISystemSettingsProvider>(),
            sp.GetService<Microsoft.Extensions.Options.IOptions<IngestionOptions>>(),
            workersEnabled: workersEnabled));
        services.AddSingleton<IDocumentParser, SwitchingPdfParser>();
        services.AddSingleton<DocxDocumentParser>();
        services.AddSingleton<IDocumentParser>(sp => sp.GetRequiredService<DocxDocumentParser>());
        services.AddSingleton<IDocumentParser, LegacyDocParser>();
        services.AddSingleton<IDocumentParser, XmlDocumentParser>();
        services.AddSingleton<IDocumentParser, SpreadsheetDocumentParser>();
        services.AddSingleton<IDocumentParser, ImageDocumentParser>();
        services.AddSingleton<ITextChunker, MarkdownAwareTextChunker>();
        services.AddScoped<DocumentIngestionService>();
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<RagChatService>(
            sp, sp.GetRequiredKeyedService<IChatClient>("bounded-retry")));
        services.AddScoped<IParallelRetrieval, ParallelRetrieval>();
        services.AddScoped(sp =>
        {
            var router = sp.GetRequiredService<AiModelRouter>();
            var enabled = configuration.GetValue<bool?>("Rag:EnableAgentPlanner");
            return new AgentPlanner(sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
                sp.GetRequiredService<PromptSession>(),
                async ct => enabled ?? !(await router.ResolveRoleSettingsAsync(AiRoutingRole.Chat, ct)).IsMock,
                sp.GetService<Microsoft.Extensions.Logging.ILogger<AgentPlanner>>());
        });
        services.AddScoped<IExchangeRateStore, PostgresExchangeRateStore>();
        services.AddScoped<QuoteCurrencyConversion>();
        services.AddScoped<IStructuredTableQueryService, StructuredTableQueryService>();
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<RetrievalEvaluator>(
            sp, sp.GetRequiredKeyedService<IChatClient>("bounded-retry")));
        services.AddSingleton<EvalExecutionGate>();
        services.AddSingleton<StudioAudioCache>();
        services.AddScoped<StudioService>(sp => ActivatorUtilities.CreateInstance<StudioService>(
            sp, sp.GetRequiredKeyedService<IChatClient>("bounded-retry")));
        services.AddScoped<ReadOnlyMcpService>();

        RegisterRoutedAiClients(services, aiOptions, chatOptions, embeddingOptions, providersOptions);

        var resolvedChat = ResolvedChatSettings.ResolveChat(aiOptions, chatOptions, providersOptions);
        var resolvedOcr = ResolvedChatSettings.ResolveOcr(aiOptions, providersOptions);
        var hasDynamicProviders = !string.IsNullOrWhiteSpace(providersOptions.OpenAI.ApiKey)
            || !string.IsNullOrWhiteSpace(providersOptions.Gemini.ApiKey)
            || !string.IsNullOrWhiteSpace(providersOptions.Ollama.BaseUrl);
        var isMockChat = resolvedChat.IsMock;
        services.AddSingleton(new ChunkingPolicy(ingestionOptions.ChunkMaxChars, ingestionOptions.ChunkOverlapChars));
        services.AddScoped(sp =>
        {
            var router = sp.GetRequiredService<AiModelRouter>();
            return new PromptSession(
                sp.GetRequiredService<IPromptSource>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PromptSession>>(),
                isMockChat ? "Mock" : resolvedChat.Provider,
                isMockChat ? "Mock" : resolvedChat.Model,
                async ct =>
                {
                    var current = await router.ResolveRoleSettingsAsync(AiRoutingRole.Chat, ct);
                    return current.IsMock ? ("Mock", "Mock") : (current.Provider, current.Model);
                });
        });
        services.AddScoped<IQueryRewriter>(sp =>
        {
            var router = sp.GetRequiredService<AiModelRouter>();
            return new QueryRewriter(
                sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<QueryRewriter>>(),
                isMockChat,
                sp.GetRequiredService<PromptSession>(),
                sp.GetService<RagContextPolicy>(),
                async ct => (await router.ResolveRoleSettingsAsync(AiRoutingRole.Chat, ct)).IsMock);
        });
        services.AddScoped<ITableQueryTranslator>(sp =>
        {
            var router = sp.GetRequiredService<AiModelRouter>();
            return new TableQueryTranslator(
                sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<TableQueryTranslator>>(),
                isMockChat,
                sp.GetRequiredService<PromptSession>(),
                sp.GetService<RagContextPolicy>(),
                async ct => (await router.ResolveRoleSettingsAsync(AiRoutingRole.Chat, ct)).IsMock);
        });
        services.AddScoped<IGroundingJudge>(sp =>
        {
            var router = sp.GetRequiredService<AiModelRouter>();
            return new GroundingJudge(
                sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<GroundingJudge>>(),
                isMockChat,
                sp.GetRequiredService<PromptSession>(),
                sp.GetService<RagContextPolicy>(),
                async ct => (await router.ResolveRoleSettingsAsync(AiRoutingRole.Chat, ct)).IsMock,
                sp.GetService<TimeProvider>());
        });
        services.AddScoped(sp =>
        {
            var router = sp.GetRequiredService<AiModelRouter>();
            return new DocumentTreeSummaryService(
                sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
                sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
                isMockChat,
                sp.GetRequiredService<PromptSession>(),
                sp.GetService<EmbeddingPolicy>(),
                sp.GetService<RagContextPolicy>(),
                async ct => (await router.ResolveRoleSettingsAsync(AiRoutingRole.Chat, ct)).IsMock,
                sp.GetService<TimeProvider>());
        });
        if (resolvedOcr.IsMock && !hasDynamicProviders)
        {
            services.AddSingleton<IOcrService, MockOcrService>();
        }
        else
        {
            services.AddSingleton<IOcrService>(sp => ActivatorUtilities.CreateInstance<VisionLlmOcrService>(
                sp, sp.GetRequiredKeyedService<IChatClient>("ocr-vision-bounded-retry")));
        }

        var resolvedEmb = ResolvedEmbeddingSettings.Resolve(aiOptions, embeddingOptions, providersOptions);
        var modelSig = EmbeddingSignatureFormatter.Format(
            resolvedEmb.Provider, resolvedEmb.Model, resolvedEmb.Dimensions, embeddingOptions.ContextualPrefix);
        services.AddSingleton(BuildEmbeddingPolicy(embeddingOptions, resolvedEmb, modelSig));
        services.AddSingleton(sp =>
        {
            var settingsProvider = sp.GetRequiredService<ISystemSettingsProvider>();
            return new RagContextPolicy(
                Math.Max(0, ragOptions.FullContextMaxTokens),
                ragOptions.ChatMaxOutputTokens,
                ragOptions.QueryRewriteMaxOutputTokens,
                ragOptions.TreeSummaryMaxOutputTokens,
                ragOptions.GroundingJudgeMaxOutputTokens,
                ragOptions.EvaluationMaxOutputTokens,
                ragOptions.QueryRewriteTimeoutMs,
                ragOptions.EnableQueryRewrite,
                async ct =>
                {
                    var eff = await settingsProvider.GetCurrentAsync(ct);
                    return (eff.EffectiveFullContextMaxTokens, eff.ChatMaxOutputTokens);
                },
                Math.Clamp(ragOptions.EvaluationAnswerTimeoutMs, 1000, 600_000),
                Math.Clamp(ragOptions.GroundingJudgeTimeoutMs, 1000, 300_000),
                Math.Clamp(ragOptions.CloudFirstTokenTimeoutSec, 5, 600),
                Math.Clamp(ragOptions.LocalFirstTokenTimeoutSec, 5, 600),
                string.Equals(ragOptions.RetrievalMode, "Auto", StringComparison.OrdinalIgnoreCase)
                    ? DocMind.Domain.Models.RetrievalMode.Auto
                    : DocMind.Domain.Models.RetrievalMode.Fast,
                Math.Clamp(ragOptions.MaxRetrievalRounds, 1, 2),
                Math.Clamp(ragOptions.MaxToolCallsPerRequest, 1, 12),
                Math.Clamp(ragOptions.MaxRetrievalBudgetMs, 1000, 120_000),
                Math.Clamp(ragOptions.MaxSupplementaryEvidenceTokens, 1000, 100_000));
        });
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
            LocalEndpointGuard.EnsureAllowedEndpoint(aiOptions.LocalOnly, "Rerank", endpoint.ToString());
            var minScore = configuration.GetValue<double?>("Rerank:MinScore");
            if (minScore.HasValue && !double.IsFinite(minScore.Value))
                throw new InvalidOperationException("Invalid cross-encoder MinScore configuration.");
            var maxConcurrency = Math.Clamp(configuration.GetValue("Rerank:MaxConcurrency", 2), 1, 64);
            var httpTimeoutMs = Math.Clamp(configuration.GetValue<int?>("Rerank:HttpTimeoutMs") ?? timeoutMs, 100, 60000);
            var queueTimeoutMs = Math.Clamp(configuration.GetValue<int?>("Rerank:QueueTimeoutMs") ?? timeoutMs, 100, 60000);
            var fallbackMinVectorScore = configuration.GetValue("Rerank:FallbackMinVectorScore", 0.25);
            services.AddHttpClient("CrossEncoder").ConfigurePrimaryHttpMessageHandler(
                () => new HttpClientHandler { AllowAutoRedirect = false });
            services.AddSingleton<IReranker>(sp => new HttpCrossEncoderReranker(
                sp.GetRequiredService<IHttpClientFactory>(), endpoint, api, model, key, httpTimeoutMs, minScore,
                maxConcurrency: maxConcurrency,
                logger: sp.GetService<Microsoft.Extensions.Logging.ILogger<HttpCrossEncoderReranker>>(),
                queueTimeoutMs: queueTimeoutMs,
                fallbackMinVectorScore: fallbackMinVectorScore));
        }
        else if (provider == "llm" && !isMockChat)
        {
            services.AddScoped<IReranker>(sp => new LlmReranker(sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
                sp.GetRequiredService<PromptSession>(), timeoutMs, logger: sp.GetService<Microsoft.Extensions.Logging.ILogger<LlmReranker>>()));
        }
        else if (provider is "none" or "llm") services.AddSingleton<IReranker, NoOpReranker>();
        else throw new InvalidOperationException("Unknown Rerank:Provider.");

        return services;
    }

    private static void RegisterRoutedAiClients(
        IServiceCollection services,
        AiOptions ai,
        ChatModelOptions chat,
        EmbeddingOptions emb,
        ProvidersOptions providers)
    {
        var hasDynamicProviders = !string.IsNullOrWhiteSpace(providers.OpenAI.ApiKey)
            || !string.IsNullOrWhiteSpace(providers.Gemini.ApiKey)
            || !string.IsNullOrWhiteSpace(providers.Ollama.BaseUrl);
        var resolvedChat = ResolvedChatSettings.ResolveChat(ai, chat, providers);
        var resolvedEmb = ResolvedEmbeddingSettings.Resolve(ai, emb, providers);

        if (!hasDynamicProviders && resolvedChat.IsMock && resolvedEmb.IsMock)
        {
            RegisterAiClients(services, ai, emb);
            return;
        }

        services.AddKeyedSingleton<IEmbeddingGenerator<string, Embedding<float>>>("uncached-embedding",
            (sp, _) => new UsageTrackingEmbeddingGenerator(
                new DynamicAiEmbeddingGenerator(sp.GetRequiredService<AiModelRouter>()),
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
                sp.GetRequiredService<TimeProvider>()));
        RegisterCachedScopedEmbeddingGenerator(
            services,
            async (sp, ct) =>
            {
                var resolved = await sp.GetRequiredService<AiModelRouter>().ResolveEmbeddingSettingsAsync(ct);
                return (resolved.Provider, resolved.Model, resolved.Dimensions, resolved.IsMock);
            });
        services.AddScoped<IEmbeddingTargetResolver, RoutedEmbeddingTargetResolver>();
        services.AddSingleton<IChatClient>(
            sp => new UsageTrackingChatClient(
                new DynamicAiRoleChatClient(sp.GetRequiredService<AiModelRouter>(), AiRoutingRole.Chat, boundedNoSdkRetry: false),
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton<IChatClient>("bounded-retry",
            (sp, _) => new UsageTrackingChatClient(
                new DynamicAiRoleChatClient(sp.GetRequiredService<AiModelRouter>(), AiRoutingRole.Chat, boundedNoSdkRetry: true),
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton<IChatClient>("ocr-vision-bounded-retry",
            (sp, _) => new DynamicAiRoleChatClient(sp.GetRequiredService<AiModelRouter>(), AiRoutingRole.VisionOcr, boundedNoSdkRetry: true));
        services.AddSingleton<IOcrEscalationResolver, RouterOcrEscalationResolver>();
        services.AddSingleton<IAudioSpeechSynthesizer>(sp => new OpenAiAudioSynthesizer(
            ct => sp.GetRequiredService<AiModelRouter>().GetAudioOpenAiClientAsync(ct),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<OpenAiAudioSynthesizer>>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
            sp.GetRequiredService<TimeProvider>()));
    }

    internal static void RegisterAiClients(IServiceCollection services, AiOptions ai, EmbeddingOptions? emb = null)
    {
        var effectiveEmb = emb ?? new EmbeddingOptions();
        var resolvedEmb = ResolvedEmbeddingSettings.Resolve(ai, effectiveEmb);
        RegisterEmbeddingGenerator(services, resolvedEmb, effectiveEmb.ContextualPrefix, ai.LocalOnly);

        if (ai.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(ai.ApiKey))
        {
            services.AddSingleton<IChatClient>(sp => new UsageTrackingChatClient(
                new MockChatClient(),
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
                sp.GetRequiredService<TimeProvider>()));
            services.AddKeyedSingleton<IChatClient>("bounded-retry", (sp, _) => sp.GetRequiredService<IChatClient>());
            services.AddKeyedSingleton<IChatClient>("ocr-vision-bounded-retry", (_, _) => new MockChatClient());
            services.AddSingleton<IAudioSpeechSynthesizer>(sp => new OpenAiAudioSynthesizer(
                (OpenAIClient?)null,
                sp.GetService<Microsoft.Extensions.Logging.ILogger<OpenAiAudioSynthesizer>>()));
            return;
        }

        LocalEndpointGuard.EnsureAllowedProvider(ai.LocalOnly, "AI", ai.Provider, isMock: false,
            string.IsNullOrWhiteSpace(ai.BaseUrl) ? ResolvedChatSettings.DefaultBaseUrl(ai.Provider) : ai.BaseUrl);

        var clientOptions = CreateOpenAiClientOptions(ai.Provider, ai.BaseUrl);
        var isOpenAiNative = !ai.LocalOnly
            && ai.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(ai.BaseUrl);

        var openAiClient = new OpenAIClient(new ApiKeyCredential(ai.ApiKey), clientOptions);
        // The four bounded application retries use a separate client with SDK retries disabled.
        var retryOptions = new OpenAIClientOptions { Endpoint = clientOptions.Endpoint, RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0) };
        var retryClient = new OpenAIClient(new ApiKeyCredential(ai.ApiKey), retryOptions);
        services.AddKeyedSingleton<IChatClient>("bounded-retry", (sp, _) => new UsageTrackingChatClient(
            retryClient.GetChatClient(ai.ChatModel).AsIChatClient(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton<IChatClient>("ocr-vision-bounded-retry", (_, _) => retryClient.GetChatClient(ai.ChatModel).AsIChatClient());

        var esc = ResolvedChatSettings.ResolveOcrEscalation(ai);
        if (!esc.IsMock && !string.IsNullOrWhiteSpace(esc.ApiKey))
        {
            LocalEndpointGuard.EnsureAllowedProvider(ai.LocalOnly, "VisionOcrEscalation", esc.Provider, esc.IsMock, esc.BaseUrl);
            var escOpts = CreateOpenAiClientOptions(esc.Provider, esc.BaseUrl);
            escOpts.RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0);
            var escClient = new OpenAIClient(new ApiKeyCredential(esc.ApiKey), escOpts).GetChatClient(esc.Model).AsIChatClient();
            services.AddSingleton<IOcrEscalationResolver>(new StaticOcrEscalationResolver(escClient, esc.Provider, esc.Model));
        }

        services.AddSingleton<IChatClient>(sp => new UsageTrackingChatClient(
            openAiClient.GetChatClient(ai.ChatModel).AsIChatClient(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IAudioSpeechSynthesizer>(sp => new OpenAiAudioSynthesizer(
            _ => ValueTask.FromResult(isOpenAiNative ? openAiClient : null),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<OpenAiAudioSynthesizer>>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
            sp.GetRequiredService<TimeProvider>()));
    }

    private sealed class StaticOcrEscalationResolver(IChatClient client, string provider, string model) : IOcrEscalationResolver
    {
        public ValueTask<(IChatClient Client, string Provider, string Model)?> TryResolveAsync(
            string primaryProvider, string primaryModel, CancellationToken ct = default)
        {
            if (string.Equals(provider, primaryProvider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(model, primaryModel, StringComparison.OrdinalIgnoreCase))
                return ValueTask.FromResult<(IChatClient, string, string)?>(null);
            return ValueTask.FromResult<(IChatClient, string, string)?>((client, provider, model));
        }
    }

    private static void RegisterEmbeddingGenerator(IServiceCollection services, ResolvedEmbeddingSettings emb, bool contextualPrefix = false, bool localOnly = false)
    {
        var signature = EmbeddingSignatureFormatter.Format(emb.Provider, emb.Model, emb.Dimensions, contextualPrefix);
        if (emb.IsMock)
        {
            services.AddKeyedSingleton<IEmbeddingGenerator<string, Embedding<float>>>("uncached-embedding",
                (sp, _) => new UsageTrackingEmbeddingGenerator(
                    new MockEmbeddingGenerator(emb.Dimensions),
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
                    sp.GetRequiredService<TimeProvider>()));
            RegisterCachedScopedEmbeddingGenerator(services, (_, _) => ValueTask.FromResult((emb.Provider, emb.Model, emb.Dimensions, emb.IsMock)));
            RegisterStaticEmbeddingTargetResolver(services, emb, signature);
            return;
        }

        LocalEndpointGuard.EnsureAllowedProvider(localOnly, "Embedding", emb.Provider, emb.IsMock, emb.BaseUrl);

        if (string.IsNullOrWhiteSpace(emb.ApiKey))
        {
            services.AddScoped<IEmbeddingGenerator<string, Embedding<float>>>(
                _ => new UnavailableEmbeddingGenerator(
                    $"Embedding:ApiKey is required for embedding provider '{emb.Provider}' when Ai:Provider uses a different endpoint."));
            RegisterStaticEmbeddingTargetResolver(services, emb, signature);
            return;
        }

        var embClientOptions = CreateOpenAiClientOptions(emb.Provider, emb.BaseUrl);
        var embClient = new OpenAIClient(new ApiKeyCredential(emb.ApiKey), embClientOptions);
        var embeddings = embClient.GetEmbeddingClient(emb.Model).AsIEmbeddingGenerator();
        var innerEmbeddings = emb.RequestDimensions
            ? new EmbeddingGeneratorBuilder<string, Embedding<float>>(embeddings)
                .ConfigureOptions(options => options.Dimensions ??= emb.Dimensions).Build()
            : embeddings;
        services.AddKeyedSingleton<IEmbeddingGenerator<string, Embedding<float>>>("uncached-embedding",
            (sp, _) => new UsageTrackingEmbeddingGenerator(
                innerEmbeddings,
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>(),
                sp.GetRequiredService<TimeProvider>()));
        RegisterCachedScopedEmbeddingGenerator(services, (_, _) => ValueTask.FromResult((emb.Provider, emb.Model, emb.Dimensions, emb.IsMock)));
        RegisterStaticEmbeddingTargetResolver(services, emb, signature);
    }

    internal static EmbeddingPolicy BuildEmbeddingPolicy(
        EmbeddingOptions embeddingOptions,
        ResolvedEmbeddingSettings resolved,
        string signature)
    {
        var isGemini = resolved.Provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase);
        var maxBatchInputs = Math.Clamp(embeddingOptions.MaxBatchInputs, 1, isGemini ? 100 : EmbeddingBatchExecutor.ApiMaxBatchInputs);
        var maxInputTokens = Math.Clamp(embeddingOptions.MaxInputTokens, 256, isGemini ? 2_000 : EmbeddingBatchExecutor.ApiMaxInputTokens);
        var maxBatchTokens = Math.Max(
            maxInputTokens,
            Math.Clamp(embeddingOptions.MaxBatchTokens, 1_000, EmbeddingBatchExecutor.ApiMaxBatchTokens));
        return new EmbeddingPolicy(
            embeddingOptions.ContextualPrefix,
            maxBatchInputs,
            maxBatchTokens,
            maxInputTokens,
            signature);
    }

    private static void RegisterStaticEmbeddingTargetResolver(
        IServiceCollection services,
        ResolvedEmbeddingSettings emb,
        string signature)
    {
        services.AddScoped<IEmbeddingTargetResolver>(sp =>
        {
            var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<EmbeddingOptions>>().Value;
            return new StaticEmbeddingTargetResolver(
                sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
                signature,
                BuildEmbeddingPolicy(opts, emb, signature));
        });
    }

    private sealed class StaticEmbeddingTargetResolver(
        IEmbeddingGenerator<string, Embedding<float>> generator,
        string signature,
        EmbeddingPolicy policy) : IEmbeddingTargetResolver
    {
        public ValueTask<PinnedEmbeddingTarget> PinAsync(CancellationToken ct = default)
            => ValueTask.FromResult(new PinnedEmbeddingTarget(generator, signature, policy));
    }

    private sealed class RoutedEmbeddingTargetResolver(
        AiModelRouter router,
        ITenantContext tenantContext,
        IEmbeddingCacheStore cacheStore,
        Microsoft.Extensions.Options.IOptions<EmbeddingOptions> embeddingOptions,
        IServiceScopeFactory scopeFactory,
        Microsoft.AspNetCore.Http.IHttpContextAccessor httpContextAccessor,
        TimeProvider clock,
        Microsoft.Extensions.Logging.ILogger<CachingEmbeddingGenerator>? cacheLogger = null) : IEmbeddingTargetResolver
    {
        public async ValueTask<PinnedEmbeddingTarget> PinAsync(CancellationToken ct = default)
        {
            var resolved = await router.ResolveEmbeddingSettingsAsync(ct);
            var signature = EmbeddingSignatureFormatter.Format(
                resolved.Provider, resolved.Model, resolved.Dimensions, embeddingOptions.Value.ContextualPrefix);
            var policy = BuildEmbeddingPolicy(embeddingOptions.Value, resolved, signature);
            var pinnedRaw = router.GetEmbeddingGenerator(resolved);
            var tracked = new UsageTrackingEmbeddingGenerator(pinnedRaw, scopeFactory, httpContextAccessor, clock);
            var target = (resolved.Provider, resolved.Model, resolved.Dimensions, resolved.IsMock);
            var cached = new CachingEmbeddingGenerator(
                tracked,
                tenantContext,
                cacheStore,
                embeddingOptions,
                clock,
                cacheLogger,
                _ => ValueTask.FromResult(target));
            return new PinnedEmbeddingTarget(cached, signature, policy);
        }
    }

    private static void RegisterCachedScopedEmbeddingGenerator(
        IServiceCollection services,
        Func<IServiceProvider, CancellationToken, ValueTask<(string Provider, string Model, int Dimensions, bool IsMock)>> resolveTarget)
    {
        services.AddScoped<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
            new CachingEmbeddingGenerator(
                sp.GetRequiredKeyedService<IEmbeddingGenerator<string, Embedding<float>>>("uncached-embedding"),
                sp.GetRequiredService<ITenantContext>(),
                sp.GetRequiredService<IEmbeddingCacheStore>(),
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<EmbeddingOptions>>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<Microsoft.Extensions.Logging.ILogger<CachingEmbeddingGenerator>>(),
                ct => resolveTarget(sp, ct)));
    }

    private static string ApplySafePoolDefaults(string connectionString, int? configuredMaxPoolSize = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0) keys.Add(part[..eq].Trim());
        }

        if (builder.Pooling && !keys.Contains("Maximum Pool Size") && !keys.Contains("MaxPoolSize"))
            builder.MaxPoolSize = Math.Clamp(configuredMaxPoolSize ?? 25, 5, 200);
        if (!keys.Contains("Timeout"))
            builder.Timeout = 15;
        if (!keys.Contains("Command Timeout") && !keys.Contains("CommandTimeout"))
            builder.CommandTimeout = 30;
        return builder.ConnectionString;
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
