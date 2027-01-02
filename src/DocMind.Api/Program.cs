using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using DocMind.Api.Endpoints;
using DocMind.Api.Middleware;
using DocMind.Api.Security;
using DocMind.Api.Telemetry;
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
var adminKeyPermitsPerMin = Math.Clamp(apiOptions.AdminKeyRateLimitPermitsPerMinute, 1, 10_000);
var preAuthIpPermitsPerMin = Math.Clamp(apiOptions.PreAuthIpRateLimitPermitsPerMinute, 10, 100_000);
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
builder.Services.AddOptionalOtlpTelemetry(builder.Configuration);
var allowedOrigins = TenantAuthMiddlewareExtensions.ResolveAllowedOrigins(builder.Configuration, builder.Environment);

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .WithExposedHeaders("Accept-Ranges", "Content-Range", "Content-Disposition", "ETag")
            .AllowCredentials());
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("rag-api", httpContext =>
    {
        var tenantCtx = httpContext.RequestServices.GetService<ITenantContext>();
        var tenantId = tenantCtx?.TenantId.ToString("D")
            ?? httpContext.Connection.RemoteIpAddress?.ToString()
            ?? "anon";
        var owner = tenantCtx?.GetOwnerUserId() ?? "anon";
        var perUserKey = $"{tenantId}:{owner}";
        return RateLimitPartition.GetSlidingWindowLimiter(perUserKey, _ => new SlidingWindowRateLimiterOptions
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

ValidateLocalOnlyPolicy(app.Configuration);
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

// Defense-in-depth security headers for self-hosted deployments (in addition to Cloudflare Edge).
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers.TryAdd("X-Frame-Options", "DENY");
        context.Response.Headers.TryAdd("X-Content-Type-Options", "nosniff");
        context.Response.Headers.TryAdd("Referrer-Policy", "no-referrer");
        return Task.CompletedTask;
    });
    await next();
});

var forwardedOptsSnapshot = app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
var expectedEdgeSecretHash = string.IsNullOrWhiteSpace(apiOptions.EdgeSharedSecret)
    ? null
    : SHA256.HashData(Encoding.UTF8.GetBytes(apiOptions.EdgeSharedSecret));
var isDevEnv = app.Environment.IsDevelopment();

// Evaluate trusted proxy peer + EdgeSharedSecret BEFORE UseForwardedHeaders so untrusted or unauthenticated
// proxy hops cannot spoof X-Forwarded-For, X-DocMind-Client-IP, or CF-Connecting-IP.
if (apiOptions.TrustCloudflareHeaders)
{
    app.Use(async (context, next) =>
    {
        var trustedPeer = IsTrustedProxyPeer(context.Connection.RemoteIpAddress, forwardedOptsSnapshot);
        var secretOk = EdgeSecretMatches(context.Request.Headers, expectedEdgeSecretHash, isDevEnv);
        if (trustedPeer && !secretOk)
        {
            app.Logger.LogWarning(
                "Trusted proxy request from {RemoteIp} ignored for forwarded IP headers due to missing or invalid X-DocMind-Edge-Secret.",
                context.Connection.RemoteIpAddress);
        }
        context.Items["DocMind.EdgeHeadersTrusted"] = trustedPeer && secretOk;
        await next();
    });

    app.UseWhen(
        context => context.Items.TryGetValue("DocMind.EdgeHeadersTrusted", out var trusted) && trusted is true,
        branch =>
        {
            branch.UseForwardedHeaders();
            branch.Use(async (context, next) =>
            {
                var clientIpRaw = context.Request.Headers.TryGetValue("X-DocMind-Client-IP", out var edgeHeader)
                    && !string.IsNullOrWhiteSpace(edgeHeader)
                    ? edgeHeader.ToString()
                    : context.Request.Headers["CF-Connecting-IP"].ToString();

                if (IPAddress.TryParse(clientIpRaw.Split(',')[0].Trim(), out var cfIp))
                {
                    context.Connection.RemoteIpAddress = cfIp;
                }
                await next();
            });
        });
}
else
{
    app.UseForwardedHeaders();
}

// Tier-1 pre-auth IP rate limiter runs BEFORE UseTenantAuth so X-Admin-Key brute-force attempts
// are throttled with 429 before TenantAuthMiddleware short-circuits with 401.
var preAuthAdminKeyLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
{
    var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    return RateLimitPartition.GetFixedWindowLimiter($"admin-key:{ip}", _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = adminKeyPermitsPerMin,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0
    });
});
var preAuthIpLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
{
    var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    return RateLimitPartition.GetFixedWindowLimiter($"pre-auth-ip:{ip}", _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = preAuthIpPermitsPerMin,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0
    });
});
var tenantAggregateLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
{
    var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId.ToString("D")
        ?? context.Connection.RemoteIpAddress?.ToString()
        ?? "anon";
    var tenantCeiling = Math.Max(ragPermitsPerMin, ragPermitsPerMin * 3);
    return RateLimitPartition.GetSlidingWindowLimiter($"tenant-agg:{tenantId}", _ => new SlidingWindowRateLimiterOptions
    {
        PermitLimit = tenantCeiling,
        Window = TimeSpan.FromMinutes(1),
        SegmentsPerWindow = 4,
        QueueLimit = 0
    });
});
app.Lifetime.ApplicationStopping.Register(() =>
{
    preAuthAdminKeyLimiter.Dispose();
    preAuthIpLimiter.Dispose();
    tenantAggregateLimiter.Dispose();
});

app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;
    if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
        && !path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
    {
        if (context.Request.Headers.ContainsKey("X-Admin-Key"))
        {
            using var adminLease = preAuthAdminKeyLimiter.AttemptAcquire(context, 1);
            if (!adminLease.IsAcquired)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.Response.WriteAsJsonAsync(new { error = "Too many admin key attempts.", code = "rate_limited" }, context.RequestAborted);
                return;
            }
        }

        using var ipLease = preAuthIpLimiter.AttemptAcquire(context, 1);
        if (!ipLease.IsAcquired)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.Response.WriteAsJsonAsync(new { error = "Too many requests from this IP.", code = "rate_limited" }, context.RequestAborted);
            return;
        }
    }

    await next();
});

app.UseCors();
app.UseTenantAuth();
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;
    if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
        && !HttpMethods.IsGet(context.Request.Method)
        && !HttpMethods.IsHead(context.Request.Method)
        && !path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase))
    {
        using var lease = tenantAggregateLimiter.AttemptAcquire(context, 1);
        if (!lease.IsAcquired)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.Response.WriteAsJsonAsync(new { error = "Tenant aggregate rate limit exceeded.", code = "tenant_rate_limited" }, context.RequestAborted);
            return;
        }
    }
    await next();
});
app.UseRateLimiter();

if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("OpenApi:Enabled"))
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

// Tier-2 post-auth per-tenant rate limiter convention: every state-changing /api/* endpoint
// automatically enforces "rag-api" unless it explicitly declares its own policy (e.g. "auth-redeem")
// or is /api/auth/logout. GET polling/asset/Range endpoints remain exempt from the 60/min mutation cap.
var apiRoutes = app.MapGroup("");
((IEndpointConventionBuilder)apiRoutes).Add(endpointBuilder =>
{
    if (endpointBuilder is RouteEndpointBuilder route
        && route.RoutePattern.RawText is { } raw
        && raw.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
        && !raw.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase)
        && !endpointBuilder.Metadata.OfType<EnableRateLimitingAttribute>().Any()
        && !endpointBuilder.Metadata.OfType<DisableRateLimitingAttribute>().Any())
    {
        var methods = endpointBuilder.Metadata.OfType<HttpMethodMetadata>()
            .SelectMany(m => m.HttpMethods);
        if (methods.Any(m => HttpMethods.IsPost(m) || HttpMethods.IsPut(m) || HttpMethods.IsPatch(m) || HttpMethods.IsDelete(m)))
        {
            endpointBuilder.Metadata.Add(new EnableRateLimitingAttribute("rag-api"));
        }
    }
});

apiRoutes.MapAuthAndAdminEndpoints();
apiRoutes.MapExchangeRateEndpoints();
apiRoutes.MapAdminSettingsEndpoints();
apiRoutes.MapAdminOcrInspectorEndpoints();
app.MapOperationalProbes();
apiRoutes.MapNotebookAndDocumentEndpoints();
apiRoutes.MapDocumentTreeEndpoints();
apiRoutes.MapDocumentContentEndpoints();
apiRoutes.MapChatAndEvalEndpoints();
apiRoutes.MapMcpEndpoints();
apiRoutes.MapExternalSyncEndpoints();
apiRoutes.MapStudioAndNotesEndpoints();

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

    private static bool EdgeSecretMatches(IHeaderDictionary headers, byte[]? expectedSecretHash, bool isDevelopment)
    {
        if (expectedSecretHash is null) return isDevelopment;
        if (!headers.TryGetValue("X-DocMind-Edge-Secret", out var provided) || string.IsNullOrWhiteSpace(provided))
            return false;

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided.ToString()));
        return CryptographicOperations.FixedTimeEquals(providedHash, expectedSecretHash);
    }

    public static void ValidateLocalOnlyPolicy(IConfiguration configuration)
    {
        var ai = new AiOptions();
        configuration.GetSection(AiOptions.SectionName).Bind(ai);
        if (!ai.LocalOnly)
            return;

        var chat = new ChatModelOptions();
        configuration.GetSection(ChatModelOptions.SectionName).Bind(chat);
        var emb = new EmbeddingOptions();
        configuration.GetSection(EmbeddingOptions.SectionName).Bind(emb);
        var providers = new ProvidersOptions();
        configuration.GetSection(ProvidersOptions.SectionName).Bind(providers);

        var resolvedOcr = ResolvedChatSettings.ResolveOcr(ai, providers);
        LocalEndpointGuard.EnsureAllowedProvider(true, "OCR", resolvedOcr.Provider, resolvedOcr.IsMock, resolvedOcr.BaseUrl);

        var resolvedChat = ResolvedChatSettings.ResolveChat(ai, chat, providers);
        LocalEndpointGuard.EnsureAllowedProvider(true, "Chat", resolvedChat.Provider, resolvedChat.IsMock, resolvedChat.BaseUrl);

        var resolvedEsc = ResolvedChatSettings.ResolveOcrEscalation(ai, providers);
        LocalEndpointGuard.EnsureAllowedProvider(true, "VisionOcrEscalation", resolvedEsc.Provider, resolvedEsc.IsMock, resolvedEsc.BaseUrl);

        var resolvedEmb = ResolvedEmbeddingSettings.Resolve(ai, emb, providers);
        LocalEndpointGuard.EnsureAllowedProvider(true, "Embedding", resolvedEmb.Provider, resolvedEmb.IsMock, resolvedEmb.BaseUrl);

        var rerankEndpoint = configuration["Rerank:Endpoint"];
        if (!string.IsNullOrWhiteSpace(rerankEndpoint))
            LocalEndpointGuard.EnsureAllowedEndpoint(true, "Rerank", rerankEndpoint);

        var storage = configuration.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>() ?? new();
        if (storage.Provider.Equals("S3", StringComparison.OrdinalIgnoreCase))
            LocalEndpointGuard.EnsureAllowedEndpoint(true, "Storage (S3)", storage.ServiceUrl);

        var sidecarUrl = configuration["Ingestion:PdfLayoutSidecarUrl"];
        if (!string.IsNullOrWhiteSpace(sidecarUrl))
            LocalEndpointGuard.EnsureAllowedEndpoint(true, "PdfLayoutSidecar", sidecarUrl);

        var otlpEndpoint = OtlpTelemetryExtensions.ResolveOtlpEndpoint(configuration);
        if (otlpEndpoint is not null)
            LocalEndpointGuard.EnsureAllowedEndpoint(true, "Telemetry (OTLP)", otlpEndpoint.ToString());
    }

    public static void ValidateProductionSecurity(IConfiguration configuration, IHostEnvironment environment)
    {
        ValidateLocalOnlyPolicy(configuration);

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

        var api = new ApiOptions();
        configuration.GetSection(ApiOptions.SectionName).Bind(api);
        if (api.TrustCloudflareHeaders
            && (string.IsNullOrWhiteSpace(api.EdgeSharedSecret)
                || Encoding.UTF8.GetByteCount(api.EdgeSharedSecret) < 32))
            throw new InvalidOperationException("Api:EdgeSharedSecret must be configured with at least 32 UTF-8 bytes when Api:TrustCloudflareHeaders is enabled outside Development.");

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
