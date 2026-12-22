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

DotEnvLoader.LoadEnvLocal(Directory.GetCurrentDirectory());

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddProvider(new DocMind.Api.RetryFileLoggerProvider(string.IsNullOrWhiteSpace(builder.Configuration["RetryLog:Path"]) ? Path.Combine(builder.Environment.ContentRootPath, "logs", "retry.jsonl") : builder.Configuration["RetryLog:Path"]!));

const long maxUploadBytes = 50L * 1024 * 1024;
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
            PermitLimit = 60,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 4,
            QueueLimit = 0
        });
    });
    options.AddFixedWindowLimiter("auth-redeem", o =>
    {
        o.PermitLimit = 10;
        o.Window = TimeSpan.FromMinutes(1);
        o.QueueLimit = 0;
    });
});

var app = builder.Build();

ValidateProductionSecurity(app.Configuration, app.Environment);

if (!app.Configuration.GetValue<bool>("Persistence:UseInMemoryStore"))
{
    const int postgresEmbeddingDimensions = 1536;
    var aiOptions = app.Services.GetRequiredService<IOptions<AiOptions>>().Value;
    if (aiOptions.EmbeddingDimensions != postgresEmbeddingDimensions)
    {
        app.Logger.LogWarning(
            "Ai:EmbeddingDimensions is configured as {ConfiguredDimensions}. PostgreSQL document chunks require embeddings with {RequiredDimensions} dimensions.",
            aiOptions.EmbeddingDimensions,
            postgresEmbeddingDimensions);
    }

    if (app.Configuration.GetValue("Persistence:AutoMigrateOnStartup", true))
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        await db.Database.MigrateAsync();
    }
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
app.MapOperationalProbes();
app.MapNotebookAndDocumentEndpoints();
app.MapDocumentTreeEndpoints();
app.MapDocumentContentEndpoints();
app.MapChatAndEvalEndpoints();
app.MapStudioAndNotesEndpoints();

app.Run();

public partial class Program
{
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
