using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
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

// Notebooks
app.MapGet("/api/notebooks", async (IDocumentStore store, CancellationToken ct) =>
{
    await store.EnsureDefaultNotebookAsync(ct);
    var notebooks = await store.ListNotebooksAsync(ct);
    return Results.Ok(notebooks);
});

app.MapPost("/api/notebooks", async (CreateNotebookRequest req, IDocumentStore store, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Title))
        return Results.BadRequest(new { error = "Notebook title is required." });

    var notebook = new Notebook { Title = req.Title.Trim(), Description = req.Description?.Trim() };
    await store.SaveNotebookAsync(notebook, ct);
    return Results.Created($"/api/notebooks/{notebook.Id}", notebook);
});

app.MapDelete("/api/notebooks/{id:guid}", async (Guid id, IDocumentStore store, CancellationToken ct) =>
{
    var deleted = await store.DeleteNotebookAsync(id, ct);
    return deleted ? Results.NoContent() : Results.NotFound();
});

// Documents & Source Toggles
app.MapGet("/api/documents", async (Guid? notebookId, IDocumentStore store, CancellationToken ct) =>
{
    var docs = await store.ListAsync(notebookId, ct);
    return Results.Ok(docs.Select(d => new
    {
        d.Id,
        d.NotebookId,
        d.FileName,
        d.ContentType,
        d.FileSizeBytes,
        status = d.Status.ToString(),
        d.IsSelected,
        d.ChunkCount,
        d.CreatedAtUtc
    }));
});

app.MapPost("/api/documents", async (
    IFormFile file,
    Guid? notebookId,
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
        notebookId,
        ct);

    var d = outcome.Document;
    return Results.Ok(new
    {
        d.Id,
        d.NotebookId,
        d.FileName,
        d.IsSelected,
        d.ChunkCount,
        status = d.Status.ToString(),
        deduplicated = outcome.Deduplicated
    });
}).DisableAntiforgery();

app.MapPatch("/api/documents/{id:guid}/toggle", async (
    Guid id,
    bool isSelected,
    IDocumentStore store,
    CancellationToken ct) =>
{
    var updated = await store.SetSelectedAsync(id, isSelected, ct);
    return updated ? Results.Ok(new { id, isSelected }) : Results.NotFound();
});

app.MapDelete("/api/documents/{id:guid}", async (Guid id, IDocumentStore store, CancellationToken ct) =>
{
    var removed = await store.DeleteAsync(id, ct);
    return removed ? Results.NoContent() : Results.NotFound();
});

// Grounded SSE Chat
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

// Studio Artifacts & Audio Overview
app.MapGet("/api/notebooks/{notebookId:guid}/studio", async (
    Guid notebookId,
    IDocumentStore store,
    CancellationToken ct) =>
{
    var artifacts = await store.ListArtifactsAsync(notebookId, ct);
    return Results.Ok(artifacts.Select(a => new
    {
        a.Id,
        a.NotebookId,
        type = a.Type.ToString(),
        a.Title,
        a.Content,
        a.CreatedAtUtc
    }));
});

app.MapPost("/api/notebooks/{notebookId:guid}/studio", async (
    Guid notebookId,
    StudioGenerateRequest request,
    StudioService studio,
    CancellationToken ct) =>
{
    try
    {
        var artifact = await studio.GenerateArtifactAsync(notebookId, request, ct);
        return Results.Ok(new
        {
            artifact.Id,
            artifact.NotebookId,
            type = artifact.Type.ToString(),
            artifact.Title,
            artifact.Content,
            artifact.CreatedAtUtc
        });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/notebooks/{notebookId:guid}/audio-overview", async (
    Guid notebookId,
    IReadOnlyList<Guid>? documentIds,
    StudioService studio,
    CancellationToken ct) =>
{
    try
    {
        var result = await studio.GenerateAudioOverviewAsync(notebookId, documentIds, ct);
        return Results.Ok(result);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/audio/{id:guid}.mp3", (Guid id, StudioService studio) =>
{
    var bytes = studio.GetAudioBytes(id);
    return bytes is null ? Results.NotFound() : Results.File(bytes, "audio/mpeg");
});

// Notes & Pin-to-Source
app.MapGet("/api/notebooks/{notebookId:guid}/notes", async (
    Guid notebookId,
    IDocumentStore store,
    CancellationToken ct) =>
{
    var notes = await store.ListNotesAsync(notebookId, ct);
    return Results.Ok(notes);
});

app.MapPost("/api/notebooks/{notebookId:guid}/notes", async (
    Guid notebookId,
    CreateNoteRequest request,
    IDocumentStore store,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Content))
        return Results.BadRequest(new { error = "Note content cannot be empty." });

    var note = new Note
    {
        NotebookId = notebookId,
        Title = string.IsNullOrWhiteSpace(request.Title) ? "Saved Note" : request.Title.Trim(),
        Content = request.Content.Trim()
    };
    await store.SaveNoteAsync(note, ct);
    return Results.Created($"/api/notebooks/{notebookId}/notes/{note.Id}", note);
});

app.MapPost("/api/notes/{noteId:guid}/pin", async (
    Guid noteId,
    IDocumentStore store,
    DocumentIngestionService ingestion,
    CancellationToken ct) =>
{
    var note = await store.GetNoteAsync(noteId, ct);
    if (note is null) return Results.NotFound();

    if (note.IsPinnedAsSource && note.SourceDocumentId.HasValue)
        return Results.Ok(new { note, alreadyPinned = true });

    var markdown = $"# {note.Title}\n\n{note.Content}";
    var bytes = Encoding.UTF8.GetBytes(markdown);
    await using var stream = new MemoryStream(bytes);
    var fileName = $"note-{note.Id.ToString()[..8]}.md";

    var outcome = await ingestion.IngestAsync(stream, fileName, "text/markdown", bytes.Length, note.NotebookId, ct);
    note.IsPinnedAsSource = true;
    note.SourceDocumentId = outcome.Document.Id;
    await store.SaveNoteAsync(note, ct);

    return Results.Ok(new { note, documentId = outcome.Document.Id, alreadyPinned = false });
});

app.MapDelete("/api/notes/{noteId:guid}", async (Guid noteId, IDocumentStore store, CancellationToken ct) =>
{
    var removed = await store.DeleteNoteAsync(noteId, ct);
    return removed ? Results.NoContent() : Results.NotFound();
});

// Demo Seed & Evaluation
app.MapPost("/api/demo/seed", async (
    Guid? notebookId,
    DocumentIngestionService ingestion,
    IDocumentStore store,
    IWebHostEnvironment env,
    CancellationToken ct) =>
{
    var targetNotebookId = notebookId ?? (await store.EnsureDefaultNotebookAsync(ct)).Id;
    var sampleDir = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "..", "docs", "sample-docs"));
    if (!Directory.Exists(sampleDir))
        return Results.NotFound(new { error = $"Sample directory not found at {sampleDir}" });

    var seeded = new List<object>();
    foreach (var path in Directory.GetFiles(sampleDir, "*.md"))
    {
        await using var fs = File.OpenRead(path);
        var outcome = await ingestion.IngestAsync(fs, Path.GetFileName(path), "text/markdown", fs.Length, targetNotebookId, ct);
        seeded.Add(new { outcome.Document.Id, outcome.Document.FileName, outcome.Document.ChunkCount, outcome.Deduplicated });
    }

    return Results.Ok(new { notebookId = targetNotebookId, seeded });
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
