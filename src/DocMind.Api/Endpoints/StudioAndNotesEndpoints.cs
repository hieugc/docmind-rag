using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Api.Endpoints;

public static class StudioAndNotesEndpoints
{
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
        });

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
        });

        app.MapGet("/api/audio/{id:guid}.mp3", (Guid id, StudioService studio) =>
        {
            var bytes = studio.GetAudioBytes(id);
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

            var note = new Note
            {
                NotebookId = notebookId,
                Title = string.IsNullOrWhiteSpace(request.Title) ? "Saved Note" : request.Title.Trim(),
                Content = request.Content.Trim()
            };
            await store.SaveNoteAsync(note, ct);
            return Results.Created($"/api/notebooks/{notebookId}/notes/{note.Id}", note);
        });

        app.MapPatch("/api/notes/{noteId:guid}", async (
            Guid noteId, CreateNoteRequest request, IDocumentStore store, CancellationToken ct) =>
        {
            var note = await store.GetNoteAsync(noteId, ct);
            if (note is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(request.Content))
                return Results.BadRequest(new { error = "Note content cannot be empty." });

            note.Title = string.IsNullOrWhiteSpace(request.Title) ? "Saved Note" : request.Title.Trim();
            note.Content = request.Content.Trim();
            await store.SaveNoteAsync(note, ct);
            return Results.Ok(note);
        });

        app.MapPost("/api/notes/{noteId:guid}/pin", async (
            Guid noteId,
            IDocumentStore store,
            DocumentIngestionService ingestion,
            IQuotaService quotaService,
            CancellationToken ct) =>
        {
            var note = await store.GetNoteAsync(noteId, ct);
            if (note is null) return Results.NotFound();

            var check = await quotaService.TryConsumeRequestAsync(ct);
            if (!check.Allowed) return EndpointHelpers.MapQuotaFailure(check);

            var markdown = $"# {note.Title}\n\n{note.Content}";
            var bytes = Encoding.UTF8.GetBytes(markdown);
            await using var stream = new MemoryStream(bytes);
            var fileName = $"note-{note.Id.ToString()[..8]}.md";

            var outcome = await ingestion.IngestAsync(stream, fileName, "text/markdown", bytes.Length, note.NotebookId, ct);
            var alreadyPinned = note.IsPinnedAsSource && note.SourceDocumentId == outcome.Document.Id;
            note.IsPinnedAsSource = true;
            note.SourceDocumentId = outcome.Document.Id;
            await store.SaveNoteAsync(note, ct);

            return Results.Ok(new { note, documentId = outcome.Document.Id, alreadyPinned });
        });

        app.MapDelete("/api/notes/{noteId:guid}", async (Guid noteId, IDocumentStore store, CancellationToken ct) =>
        {
            var removed = await store.DeleteNoteAsync(noteId, ct);
            return removed ? Results.NoContent() : Results.NotFound();
        });
    }
}
