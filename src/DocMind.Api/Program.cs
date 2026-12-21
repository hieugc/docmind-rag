using System.Threading.RateLimiting;
using DocMind.Api.Endpoints;
using DocMind.Api.Middleware;
using DocMind.Api.Security;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;

DotEnvLoader.LoadEnvLocal(Directory.GetCurrentDirectory());

var builder = WebApplication.CreateBuilder(args);

const long maxUploadBytes = 50L * 1024 * 1024;
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = maxUploadBytes);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxUploadBytes);

builder.Services.AddOpenApi();
builder.Services.AddDocMindServices(builder.Configuration);
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins("http://localhost:3000", "http://127.0.0.1:3000")
            .AllowAnyHeader()
            .AllowAnyMethod()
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

if (!app.Configuration.GetValue<bool>("Persistence:UseInMemoryStore"))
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

app.MapOpenApi();
app.MapScalarApiReference();

app.MapAuthAndAdminEndpoints();
app.MapNotebookAndDocumentEndpoints();
app.MapChatAndEvalEndpoints();
app.MapStudioAndNotesEndpoints();

app.Run();

public partial class Program;
