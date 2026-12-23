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
        services.Configure<AuthOptions>(configuration.GetSection(AuthOptions.SectionName));
        services.Configure<IngestionOptions>(configuration.GetSection(IngestionOptions.SectionName));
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

        var useInMemory = configuration.GetValue<bool>("Persistence:UseInMemoryStore");
        if (useInMemory)
        {
            services.AddScoped<IDocumentStore, InMemoryDocumentStore>();
            services.AddScoped<IOcrCacheStore>(sp => (InMemoryDocumentStore)sp.GetRequiredService<IDocumentStore>());
            services.AddScoped<IPageChunkStore>(sp => (InMemoryDocumentStore)sp.GetRequiredService<IDocumentStore>());
            services.AddScoped<IOcrUsageStore>(sp => (InMemoryDocumentStore)sp.GetRequiredService<IDocumentStore>());
            services.AddScoped<IDocumentTreeStore>(sp => (InMemoryDocumentStore)sp.GetRequiredService<IDocumentStore>());
            services.AddScoped<IDurableIngestionStore>(sp => (InMemoryDocumentStore)sp.GetRequiredService<IDocumentStore>());
            services.AddScoped<IStructuredTableStore>(sp => (InMemoryDocumentStore)sp.GetRequiredService<IDocumentStore>());
            services.AddSingleton<InMemoryStoreState>();
            services.AddSingleton<IPromptSource>(FixedPromptSource.InMemory());
        }
        else
        {
            var connStr = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required when UseInMemoryStore is false.");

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
        }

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
        services.AddSingleton<IIngestionLeaseRunner, IngestionLeaseRunner>();

        services.AddSingleton(new IngestionQueue(ingestionOptions.ChannelCapacity));
        services.AddHostedService<DurableIngestionWorker>();
        services.AddHostedService<DocumentTreeSummaryWorker>();

        services.AddHttpClient(nameof(LayoutSidecarPdfExtractor));
        services.AddSingleton<LayoutSidecarPdfExtractor>();
        services.AddSingleton<FullPageVisionPdfExtractor>();
        services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
        services.AddSingleton<IDocumentParser, PdfDocumentParser>();
        services.AddSingleton<DocxDocumentParser>();
        services.AddSingleton<IDocumentParser>(sp => sp.GetRequiredService<DocxDocumentParser>());
        services.AddSingleton<IDocumentParser, LegacyDocParser>();
        services.AddSingleton<IDocumentParser, XmlDocumentParser>();
        services.AddSingleton<IDocumentParser, SpreadsheetDocumentParser>();
        services.AddSingleton<IDocumentParser, ImageDocumentParser>();
        services.AddSingleton<ITextChunker, RecursiveTextChunker>();
        services.AddScoped<DocumentIngestionService>();
        services.AddScoped<RagChatService>();
        services.AddScoped<IStructuredTableQueryService, StructuredTableQueryService>();
        services.AddScoped<RetrievalEvaluator>();
        services.AddSingleton<StudioAudioCache>();
        services.AddScoped<StudioService>();

        RegisterAiClients(services, aiOptions);

        var isMockAi = aiOptions.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(aiOptions.ApiKey);
        services.AddScoped(sp => new PromptSession(sp.GetRequiredService<IPromptSource>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PromptSession>>(),
            isMockAi ? "Mock" : aiOptions.Provider, isMockAi ? "Mock" : aiOptions.ChatModel));
        services.AddScoped<IQueryRewriter>(sp => new QueryRewriter(sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<QueryRewriter>>(), isMockAi, sp.GetRequiredService<PromptSession>()));
        services.AddScoped<IGroundingJudge>(sp => new GroundingJudge(sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<GroundingJudge>>(), isMockAi, sp.GetRequiredService<PromptSession>()));
        services.AddScoped(sp => new DocumentTreeSummaryService(sp.GetRequiredService<IChatClient>(),
            sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(), isMockAi, sp.GetRequiredService<PromptSession>()));
        if (isMockAi)
        {
            services.AddSingleton<IOcrService, MockOcrService>();
        }
        else
        {
            services.AddSingleton<IOcrService>(sp => ActivatorUtilities.CreateInstance<VisionLlmOcrService>(sp, sp.GetRequiredKeyedService<IChatClient>("bounded-retry")));
        }

        var rerankEnabled = configuration.GetValue<bool>("Rerank:Enabled");
        if (rerankEnabled && !isMockAi)
        {
            var timeoutMs = Math.Clamp(configuration.GetValue("Rerank:TimeoutMs", 2000), 100, 60000);
            services.AddScoped<IReranker>(sp => new LlmReranker(sp.GetRequiredKeyedService<IChatClient>("bounded-retry"),
                sp.GetRequiredService<PromptSession>(), timeoutMs, logger: sp.GetService<Microsoft.Extensions.Logging.ILogger<LlmReranker>>()));
        }
        else
        {
            services.AddSingleton<IReranker, NoOpReranker>();
        }

        return services;
    }

    internal static void RegisterAiClients(IServiceCollection services, AiOptions ai)
    {
        if (ai.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(ai.ApiKey))
        {
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
                new MockEmbeddingGenerator(ai.EmbeddingDimensions));
            services.AddSingleton<IChatClient>(new MockChatClient());
            services.AddKeyedSingleton<IChatClient>("bounded-retry", (sp, _) => sp.GetRequiredService<IChatClient>());
            services.AddSingleton<IAudioSpeechSynthesizer>(new OpenAiAudioSynthesizer(null));
            return;
        }

        var clientOptions = new OpenAIClientOptions();
        var isOpenAiNative = ai.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(ai.BaseUrl);

        if (!string.IsNullOrWhiteSpace(ai.BaseUrl))
        {
            clientOptions.Endpoint = new Uri(ai.BaseUrl);
        }
        else if (ai.Provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase))
        {
            clientOptions.Endpoint = new Uri("https://generativelanguage.googleapis.com/v1beta/openai/");
        }
        else if (ai.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase))
        {
            clientOptions.Endpoint = new Uri("http://localhost:11434/v1");
        }

        var openAiClient = new OpenAIClient(new ApiKeyCredential(ai.ApiKey), clientOptions);
        // The four bounded application retries use a separate client with SDK retries disabled.
        var retryOptions = new OpenAIClientOptions { Endpoint = clientOptions.Endpoint, RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0) };
        var retryClient = new OpenAIClient(new ApiKeyCredential(ai.ApiKey), retryOptions);
        services.AddKeyedSingleton<IChatClient>("bounded-retry", (_, _) => retryClient.GetChatClient(ai.ChatModel).AsIChatClient());

        services.AddSingleton<IChatClient>(
            openAiClient.GetChatClient(ai.ChatModel).AsIChatClient());
        var embeddings = openAiClient.GetEmbeddingClient(ai.EmbeddingModel).AsIEmbeddingGenerator();
        services.AddSingleton(ai.RequestEmbeddingDimensions
            ? new EmbeddingGeneratorBuilder<string, Embedding<float>>(embeddings)
                .ConfigureOptions(options => options.Dimensions ??= ai.EmbeddingDimensions).Build()
            : embeddings);
        services.AddSingleton<IAudioSpeechSynthesizer>(
            new OpenAiAudioSynthesizer(isOpenAiNative ? openAiClient : null));
    }
}
