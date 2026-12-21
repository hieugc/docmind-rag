using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddDocMindServices(builder.Configuration);
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins("http://localhost:3000", "http://127.0.0.1:3000")
            .AllowAnyHeader()
            .AllowAnyMethod());
});

var app = builder.Build();

if (!app.Configuration.GetValue<bool>("Persistence:UseInMemoryStore"))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
    await db.Database.EnsureCreatedAsync();
    await db.Database.ExecuteSqlRawAsync(
        """
        CREATE INDEX IF NOT EXISTS ix_document_chunks_fts
        ON document_chunks USING GIN (to_tsvector('english', "Content"));
        """);
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseCors();
app.MapOpenApi();
app.MapScalarApiReference();

app.MapGet("/api/health", (IOptions<AiOptions> ai, IConfiguration cfg) =>
{
    var effectiveProvider = string.IsNullOrWhiteSpace(ai.Value.ApiKey) ? "Mock" : ai.Value.Provider;
    var storeType = cfg.GetValue<bool>("Persistence:UseInMemoryStore") ? "InMemory" : "PostgreSQL+pgvector";
    return Results.Ok(new
    {
        status = "healthy",
        provider = effectiveProvider,
        chatModel = ai.Value.ChatModel,
        embeddingModel = ai.Value.EmbeddingModel,
        store = storeType
    });
});

app.MapGet("/api/documents", async (IDocumentStore store, CancellationToken ct) =>
{
    var docs = await store.ListAsync(ct);
    return Results.Ok(docs.Select(d => new
    {
        d.Id,
        d.FileName,
        d.ContentType,
        d.FileSizeBytes,
        status = d.Status.ToString(),
        d.ChunkCount,
        d.CreatedAtUtc
    }));
});

app.MapPost("/api/documents", async (
    IFormFile file,
    DocumentIngestionService ingestion,
    CancellationToken ct) =>
{
    if (file.Length == 0)
        return Results.BadRequest(new { error = "Uploaded file is empty." });

    await using var stream = file.OpenReadStream();
    var outcome = await ingestion.IngestAsync(
        stream,
        file.FileName,
        file.ContentType ?? "application/octet-stream",
        file.Length,
        ct);

    var d = outcome.Document;
    return Results.Ok(new
    {
        d.Id,
        d.FileName,
        d.ChunkCount,
        status = d.Status.ToString(),
        deduplicated = outcome.Deduplicated
    });
}).DisableAntiforgery();

app.MapDelete("/api/documents/{id:guid}", async (Guid id, IDocumentStore store, CancellationToken ct) =>
{
    var removed = await store.DeleteAsync(id, ct);
    return removed ? Results.NoContent() : Results.NotFound();
});

app.MapPost("/api/chat/stream", async (
    ChatRequest request,
    RagChatService chatService,
    IOptions<AiOptions> ai,
    HttpResponse response,
    CancellationToken ct) =>
{
    response.Headers.ContentType = "text/event-stream";
    response.Headers.CacheControl = "no-cache";
    response.Headers.Connection = "keep-alive";

    var provider = string.IsNullOrWhiteSpace(ai.Value.ApiKey) ? "Mock" : ai.Value.Provider;
    var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

    await foreach (var evt in chatService.StreamAnswerAsync(request, provider, ct))
    {
        var payload = JsonSerializer.Serialize(evt, jsonOptions);
        await response.WriteAsync($"data: {payload}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
});

app.MapPost("/api/demo/seed", async (
    DocumentIngestionService ingestion,
    IWebHostEnvironment env,
    CancellationToken ct) =>
{
    var sampleDir = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "..", "docs", "sample-docs"));
    if (!Directory.Exists(sampleDir))
        return Results.NotFound(new { error = $"Sample directory not found at {sampleDir}" });

    var seeded = new List<object>();
    foreach (var path in Directory.GetFiles(sampleDir, "*.md"))
    {
        await using var fs = File.OpenRead(path);
        var outcome = await ingestion.IngestAsync(fs, Path.GetFileName(path), "text/markdown", fs.Length, ct);
        seeded.Add(new { outcome.Document.Id, outcome.Document.FileName, outcome.Document.ChunkCount, outcome.Deduplicated });
    }

    return Results.Ok(new { seeded });
});

app.MapPost("/api/eval/run", async (
    RetrievalEvaluator evaluator,
    IReadOnlyList<EvalQuery>? queries,
    CancellationToken ct) =>
{
    var evalSet = queries is { Count: > 0 }
        ? queries
        : [
            new EvalQuery("What is the remote work and core collaboration hours policy?", "engineering-handbook.md", ["10:00", "15:00"]),
            new EvalQuery("How are production incidents escalated and what is the P1 SLA?", "incident-runbook.md", ["15 minutes", "P1"]),
            new EvalQuery("What database and vector index does DocMind use?", "engineering-handbook.md", ["pgvector", "HNSW"])
        ];

    var report = await evaluator.EvaluateAsync(evalSet, topK: 5, ct);
    return Results.Ok(report);
});

app.Run();

public partial class Program;
