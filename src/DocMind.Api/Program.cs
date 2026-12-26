using System.Threading.RateLimiting;
using DocMind.Api.Endpoints;
using DocMind.Api.Middleware;
using DocMind.Api.Security;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Scalar.AspNetCore;

if (args is ["prompts", .. var command])
{
    using var shutdown = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        shutdown.Cancel();
    };
    try
    {
        using var configuration = new ConfigurationManager();
        configuration.SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddEnvironmentVariables();
        Environment.ExitCode = await PromptOperator.RunAsync(command, configuration, Console.In, Console.Out, shutdown.Token);
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or UnauthorizedAccessException)
    {
        Console.WriteLine("configuration_unavailable");
        Environment.ExitCode = 1;
    }
    return;
}

DotEnvLoader.LoadEnvLocal(Directory.GetCurrentDirectory());

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddProvider(new DocMind.Api.RetryFileLoggerProvider(string.IsNullOrWhiteSpace(builder.Configuration["RetryLog:Path"]) ? Path.Combine(builder.Environment.ContentRootPath, "logs", "retry.jsonl") : builder.Configuration["RetryLog:Path"]!));

var apiOptions = new ApiOptions();
builder.Configuration.GetSection(ApiOptions.SectionName).Bind(apiOptions);
var maxUploadBytes = Math.Clamp(apiOptions.MaxUploadBytes, 1024L, 512L * 1024 * 1024);
var ragPermitsPerMin = Math.Clamp(apiOptions.RagRateLimitPermitsPerMinute, 1, 10_000);
var redeemPermitsPerMin = Math.Clamp(apiOptions.AuthRedeemRateLimitPermitsPerMinute, 1, 1000);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = maxUploadBytes);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxUploadBytes);

builder.Services.AddOpenApi();
builder.Services.AddDocMindServices(builder.Configuration);
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
if (allowedOrigins is null || allowedOrigins.Length == 0)
{
    allowedOrigins = ["http://localhost:3000", "http://127.0.0.1:3000"];
}

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .WithExposedHeaders("Accept-Ranges", "Content-Range", "Content-Disposition")
            .AllowCredentials());
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("rag-api", httpContext =>
    {
        var tenant = httpContext.RequestServices.GetService<ITenantContext>()?.TenantId.ToString()
            ?? httpContext.Connection.RemoteIpAddress?.ToString()
            ?? "anon";
        return RateLimitPartition.GetSlidingWindowLimiter(tenant, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = ragPermitsPerMin,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 4,
            QueueLimit = 0
        });
    });
    options.AddPolicy("auth-redeem", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = redeemPermitsPerMin,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });
});

var app = builder.Build();

ValidateProductionSecurity(app.Configuration, app.Environment);

const int postgresEmbeddingDimensions = 1536;
var aiOptions = app.Services.GetRequiredService<IOptions<AiOptions>>().Value;
var embeddingOptions = app.Services.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
var providersOptions = app.Services.GetRequiredService<IOptions<ProvidersOptions>>().Value;
var resolvedEmbedding = ResolvedEmbeddingSettings.Resolve(aiOptions, embeddingOptions, providersOptions);
if (resolvedEmbedding.Dimensions != postgresEmbeddingDimensions)
{
    app.Logger.LogWarning(
        "Embedding dimensions are configured as {ConfiguredDimensions}. PostgreSQL document chunks require embeddings with {RequiredDimensions} dimensions.",
        resolvedEmbedding.Dimensions,
        postgresEmbeddingDimensions);
}

if (Program.ShouldMigrateOnStartup(app.Configuration, app.Environment))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
    await db.Database.MigrateAsync();
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseCors();
app.UseTenantAuth();
app.UseRateLimiter();

if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("OpenApi:Enabled"))
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.MapAuthAndAdminEndpoints();
app.MapAdminSettingsEndpoints();
app.MapAdminOcrInspectorEndpoints();
app.MapOperationalProbes();
app.MapNotebookAndDocumentEndpoints();
app.MapDocumentTreeEndpoints();
app.MapDocumentContentEndpoints();
app.MapChatAndEvalEndpoints();
app.MapStudioAndNotesEndpoints();

app.Run();

public partial class Program
{
    public static bool ShouldMigrateOnStartup(IConfiguration configuration, IHostEnvironment environment)
        => configuration.GetValue<bool?>("Persistence:AutoMigrateOnStartup") ?? environment.IsDevelopment();

    public static void ValidateProductionSecurity(IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsDevelopment())
            return;

        var defaults = new AuthOptions();
        var auth = new AuthOptions();
        configuration.GetSection(AuthOptions.SectionName).Bind(auth);

        if (auth.Mode.Equals("DemoBypass", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Auth:Mode cannot be 'DemoBypass' outside Development.");

        if (string.IsNullOrWhiteSpace(auth.SigningKey) || auth.SigningKey == defaults.SigningKey)
            throw new InvalidOperationException("Auth:SigningKey must be overridden with a production secret outside Development.");

        if (string.IsNullOrWhiteSpace(auth.AdminApiKey) || auth.AdminApiKey == defaults.AdminApiKey)
            throw new InvalidOperationException("Auth:AdminApiKey must be overridden with a production secret outside Development.");
    }
}
