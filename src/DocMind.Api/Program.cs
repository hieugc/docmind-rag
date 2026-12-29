using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using DocMind.Api.Endpoints;
using DocMind.Api.Middleware;
using DocMind.Api.Security;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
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
var trustedProxyIps = apiOptions.TrustedProxies
    .Where(v => !string.IsNullOrWhiteSpace(v))
    .Select(v => IPAddress.TryParse(v.Trim(), out var ip) ? ip : throw new InvalidDataException($"Invalid Api:TrustedProxies entry '{v}'."))
    .ToArray();
var trustedProxyNetworks = apiOptions.TrustedNetworks
    .Where(v => !string.IsNullOrWhiteSpace(v))
    .Select(v => System.Net.IPNetwork.TryParse(v.Trim(), out var net) ? net : throw new InvalidDataException($"Invalid Api:TrustedNetworks entry '{v}'."))
    .ToArray();

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = Math.Clamp(apiOptions.ForwardLimit, 1, 10);
    foreach (var proxyIp in trustedProxyIps)
        options.KnownProxies.Add(proxyIp);
    foreach (var network in trustedProxyNetworks)
        options.KnownIPNetworks.Add(network);
});

builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = maxUploadBytes);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxUploadBytes);

builder.Services.AddOpenApi();
builder.Services.AddDocMindServices(builder.Configuration);
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
if (allowedOrigins is null || allowedOrigins.Length == 0)
{
    allowedOrigins = builder.Environment.IsDevelopment()
        ? ["http://localhost:3000", "http://127.0.0.1:3000"]
        : [];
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

var forwardedOptsSnapshot = app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
if (apiOptions.TrustCloudflareHeaders)
{
    app.Use(async (context, next) =>
    {
        context.Items["DocMind.TrustedProxyPeer"] = IsTrustedProxyPeer(context.Connection.RemoteIpAddress, forwardedOptsSnapshot);
        await next();
    });
}

app.UseForwardedHeaders();

if (apiOptions.TrustCloudflareHeaders)
{
    var expectedEdgeSecretHash = string.IsNullOrWhiteSpace(apiOptions.EdgeSharedSecret)
        ? null
        : SHA256.HashData(Encoding.UTF8.GetBytes(apiOptions.EdgeSharedSecret));

    app.Use(async (context, next) =>
    {
        if (context.Items.TryGetValue("DocMind.TrustedProxyPeer", out var rawTrusted)
            && rawTrusted is true
            && EdgeSecretMatches(context.Request.Headers, expectedEdgeSecretHash))
        {
            var clientIpRaw = context.Request.Headers.TryGetValue("X-DocMind-Client-IP", out var edgeHeader)
                && !string.IsNullOrWhiteSpace(edgeHeader)
                ? edgeHeader.ToString()
                : context.Request.Headers["CF-Connecting-IP"].ToString();

            if (IPAddress.TryParse(clientIpRaw.Split(',')[0].Trim(), out var cfIp))
            {
                context.Connection.RemoteIpAddress = cfIp;
            }
        }
        await next();
    });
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
app.MapExchangeRateEndpoints();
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

    private static bool IsTrustedProxyPeer(IPAddress? remoteIp, ForwardedHeadersOptions options)
    {
        if (remoteIp is null) return false;
        var normalized = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
        if (IPAddress.IsLoopback(normalized) || IPAddress.IsLoopback(remoteIp)) return true;
        if (options.KnownProxies.Contains(remoteIp) || options.KnownProxies.Contains(normalized)) return true;
        foreach (var network in options.KnownIPNetworks)
        {
            if (network.Contains(remoteIp) || network.Contains(normalized)) return true;
        }
        return false;
    }

    private static bool EdgeSecretMatches(IHeaderDictionary headers, byte[]? expectedSecretHash)
    {
        if (expectedSecretHash is null) return true;
        if (!headers.TryGetValue("X-DocMind-Edge-Secret", out var provided) || string.IsNullOrWhiteSpace(provided))
            return false;

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided.ToString()));
        return CryptographicOperations.FixedTimeEquals(providedHash, expectedSecretHash);
    }

    public static void ValidateProductionSecurity(IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsDevelopment())
            return;

        var defaults = new AuthOptions();
        var auth = new AuthOptions();
        configuration.GetSection(AuthOptions.SectionName).Bind(auth);

        if (!auth.Mode.Equals("Enforced", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Auth:Mode must be 'Enforced' outside Development.");

        if (string.IsNullOrWhiteSpace(auth.SigningKey)
            || auth.SigningKey == defaults.SigningKey
            || Encoding.UTF8.GetByteCount(auth.SigningKey) < 32)
            throw new InvalidOperationException("Auth:SigningKey must be overridden with a production secret of at least 32 UTF-8 bytes outside Development.");

        if (string.IsNullOrWhiteSpace(auth.AdminApiKey)
            || auth.AdminApiKey == defaults.AdminApiKey
            || Encoding.UTF8.GetByteCount(auth.AdminApiKey) < 24)
            throw new InvalidOperationException("Auth:AdminApiKey must be overridden with a production secret of at least 24 UTF-8 bytes outside Development.");

        var corsOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
        if (corsOrigins is { Length: > 0 } && corsOrigins.All(IsLocalhostOrigin))
            throw new InvalidOperationException("Cors:AllowedOrigins cannot contain only localhost origins outside Development.");
    }

    private static bool IsLocalhostOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        return uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("127.0.0.1", StringComparison.Ordinal)
            || uri.Host.Equals("::1", StringComparison.Ordinal);
    }
}
