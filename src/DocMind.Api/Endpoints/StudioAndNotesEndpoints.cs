using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Api.Endpoints;

public static class StudioAndNotesEndpoints
{
    private const int MaxNoteBytes = 200 * 1024;
    public static void MapStudioAndNotesEndpoints(this IEndpointRouteBuilder app)
    {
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
            IQuotaService quotaService,
            CancellationToken ct) =>
        {
            var check = await quotaService.TryConsumeRequestAsync(ct);
            if (!check.Allowed) return EndpointHelpers.MapQuotaFailure(check);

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
            catch (PromptUnavailableException)
            {
                return Results.Problem(statusCode: 503, title: "Generation is temporarily unavailable.");
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireRateLimiting("rag-api");

        app.MapPost("/api/notebooks/{notebookId:guid}/audio-overview", async (
            Guid notebookId,
            JsonElement? selection,
            StudioService studio,
            IQuotaService quotaService,
            CancellationToken ct) =>
        {
            var check = await quotaService.TryConsumeRequestAsync(ct);
            if (!check.Allowed) return EndpointHelpers.MapQuotaFailure(check);

            try
            {
                var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                var request = selection?.ValueKind switch
                {
                    JsonValueKind.Array => new AudioOverviewRequest(selection.Value.Deserialize<Guid[]>(options)),
                    JsonValueKind.Object => selection.Value.Deserialize<AudioOverviewRequest>(options) ?? new(),
                    null or JsonValueKind.Null => new AudioOverviewRequest(),
                    _ => throw new InvalidOperationException("Audio source selection must contain document or node identifiers.")
                };
                var result = await studio.GenerateAudioOverviewAsync(notebookId, request, ct);
                return Results.Ok(result);
            }
            catch (PromptUnavailableException)
            {
                return Results.Problem(statusCode: 503, title: "Generation is temporarily unavailable.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireRateLimiting("rag-api");

        app.MapGet("/api/notebooks/{notebookId:guid}/audio/{id:guid}.mp3", async (
            Guid notebookId, Guid id, StudioService studio, CancellationToken ct) =>
        {
            var bytes = await studio.GetAudioBytesAsync(notebookId, id, ct);
            return bytes is null ? Results.NotFound() : Results.File(bytes, "audio/mpeg", enableRangeProcessing: true);
        });

        app.MapGet("/api/audio/{id:guid}.mp3", async (Guid id, StudioService studio, CancellationToken ct) =>
        {
            var bytes = await studio.GetAudioBytesAsync(id, ct);
            return bytes is null ? Results.NotFound() : Results.File(bytes, "audio/mpeg", enableRangeProcessing: true);
        });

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
            if (Encoding.UTF8.GetByteCount(request.Content) > MaxNoteBytes)
                return Results.BadRequest(new { error = "Note content exceeds the 200 KiB limit.", code = "note_too_large" });
            if (await store.GetNotebookAsync(notebookId, ct) is null)
                return Results.NotFound(new { error = "Notebook not found." });

            var note = new Note
            {
                NotebookId = notebookId,
                Title = string.IsNullOrWhiteSpace(request.Title) ? "Saved Note" : request.Title.Trim(),
                Content = request.Content.Trim()
            };
            await store.SaveNoteAsync(note, ct);
            return Results.Created($"/api/notebooks/{notebookId}/notes/{note.Id}", note);
        }).RequireRateLimiting("rag-api");

        app.MapPatch("/api/notes/{noteId:guid}", async (
            Guid noteId, CreateNoteRequest request, IDocumentStore store, CancellationToken ct) =>
        {
            var note = await store.GetNoteAsync(noteId, ct);
            if (note is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request.Content))
                return Results.BadRequest(new { error = "Note content cannot be empty." });
            if (Encoding.UTF8.GetByteCount(request.Content) > MaxNoteBytes)
                return Results.BadRequest(new { error = "Note content exceeds the 200 KiB limit.", code = "note_too_large" });

            note.Title = string.IsNullOrWhiteSpace(request.Title) ? "Saved Note" : request.Title.Trim();
            note.Content = request.Content.Trim();
            await store.SaveNoteAsync(note, ct);
            return Results.Ok(note);
        }).RequireRateLimiting("rag-api");

        app.MapPost("/api/notes/{noteId:guid}/pin", async (
            Guid noteId,
            IDocumentStore store,
            DocumentIngestionService ingestion,
            IQuotaService quotaService,
            ISystemSettingsProvider settingsProvider,
            IOptions<IngestionOptions> ingestionOpts,
            CancellationToken ct) =>
        {
            var note = await store.GetNoteAsync(noteId, ct);
            if (note is null) return Results.NotFound();

            var markdown = $"# {note.Title}\n\n{note.Content}";
            var bytes = Encoding.UTF8.GetBytes(markdown);
            var quota = await quotaService.GetCurrentQuotaAsync(ct);
            var maxBytes = Math.Min(ingestionOpts.Value.MaxFileSizeBytes,
                quota is not null && !quota.IsBypass ? quota.MaxFileSizeBytes : long.MaxValue);
            if (bytes.LongLength > maxBytes)
                return Results.BadRequest(new { error = $"Note exceeds max file size limit ({maxBytes / (1024 * 1024)} MB).", code = "file_too_large" });

            var effectiveMaxDocs = quota is { IsBypass: false } && quota.Role.Equals("Admin", StringComparison.OrdinalIgnoreCase)
                ? int.MaxValue
                : quota?.MaxDocuments ?? (await settingsProvider.GetCurrentAsync(ct)).DefaultMaxDocumentsPerAccount;

            var check = await quotaService.TryConsumeRequestAsync(ct);
            if (!check.Allowed) return EndpointHelpers.MapQuotaFailure(check);

            await using var stream = new MemoryStream(bytes);
            var fileName = $"note-{note.Id.ToString()[..8]}.md";

            IngestionOutcome outcome;
            try
            {
                outcome = await ingestion.IngestAsync(stream, fileName, "text/markdown", bytes.Length, note.NotebookId, ct, effectiveMaxDocs);
            }
            catch (LogicalDocumentQuotaException ex)
            {
                return Results.Json(new { error = ex.Message, code = "document_limit_exceeded" }, statusCode: 429);
            }
            var alreadyPinned = note.IsPinnedAsSource && note.SourceDocumentId == outcome.Document.Id;
            note.IsPinnedAsSource = true;
            note.SourceDocumentId = outcome.Document.Id;
            await store.SaveNoteAsync(note, ct);

            return Results.Ok(new { note, documentId = outcome.Document.Id, alreadyPinned });
        }).RequireRateLimiting("rag-api");

        app.MapDelete("/api/notes/{noteId:guid}", async (Guid noteId, IDocumentStore store, CancellationToken ct) =>
        {
            var removed = await store.DeleteNoteAsync(noteId, ct);
            return removed ? Results.NoContent() : Results.NotFound();
        });
    }
}
