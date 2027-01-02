using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore
{
    public async Task<IReadOnlyList<StudioArtifact>> ListArtifactsAsync(Guid notebookId, CancellationToken ct = default)
        => await db.StudioArtifacts.AsNoTracking()
            .Where(a => a.NotebookId == notebookId)
            .OrderByDescending(a => a.CreatedAtUtc)
            .Take(MaxListResults)
            .ToListAsync(ct);

    public async Task SaveArtifactAsync(StudioArtifact artifact, CancellationToken ct = default)
    {
        artifact.TenantId = tenantContext.TenantId;
        if (string.IsNullOrWhiteSpace(artifact.OwnerUserId) || artifact.OwnerUserId == AccessOwnership.SystemOwner)
            artifact.OwnerUserId = tenantContext.GetOwnerUserId();
        db.StudioArtifacts.Add(artifact);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<Note>> ListNotesAsync(Guid notebookId, CancellationToken ct = default)
        => await db.Notes.AsNoTracking()
            .Where(n => n.NotebookId == notebookId)
            .OrderByDescending(n => n.CreatedAtUtc)
            .Take(MaxListResults)
            .ToListAsync(ct);

    public Task<Note?> GetNoteAsync(Guid noteId, CancellationToken ct = default)
        => db.Notes.FirstOrDefaultAsync(n => n.Id == noteId, ct);

    public async Task SaveNoteAsync(Note note, CancellationToken ct = default)
    {
        note.TenantId = tenantContext.TenantId;
        if (string.IsNullOrWhiteSpace(note.OwnerUserId) || note.OwnerUserId == AccessOwnership.SystemOwner)
            note.OwnerUserId = tenantContext.GetOwnerUserId();
        var exists = await db.Notes.AnyAsync(n => n.Id == note.Id, ct);
        if (!exists) db.Notes.Add(note);
        else db.Notes.Update(note);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteNoteAsync(Guid noteId, CancellationToken ct = default)
    {
        var owner = tenantContext.GetOwnerUserId();
        var query = CanMutateSharedOrForeign
            ? db.Notes
            : db.Notes.Where(n => n.OwnerUserId == owner && n.Visibility == DocumentVisibility.PrivateOwnerOnly);
        return await query.Where(n => n.Id == noteId).ExecuteDeleteAsync(ct) > 0;
    }

    public async Task<IReadOnlyList<ChatSession>> ListChatSessionsAsync(Guid notebookId, CancellationToken ct = default)
        => await db.ChatSessions.AsNoTracking()
            .Where(s => s.NotebookId == notebookId)
            .OrderByDescending(s => s.UpdatedAtUtc)
            .Take(MaxListResults)
            .ToListAsync(ct);

    public Task<ChatSession?> GetChatSessionAsync(Guid sessionId, CancellationToken ct = default)
        => db.ChatSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public async Task SaveChatSessionAsync(ChatSession session, CancellationToken ct = default)
    {
        if (session.TenantId == Guid.Empty) session.TenantId = tenantContext.TenantId;
        if (string.IsNullOrWhiteSpace(session.OwnerUserId) || session.OwnerUserId == AccessOwnership.SystemOwner)
            session.OwnerUserId = tenantContext.GetOwnerUserId();
        var exists = await db.ChatSessions.AnyAsync(s => s.Id == session.Id, ct);
        if (!exists) db.ChatSessions.Add(session);
        else db.ChatSessions.Update(session);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteChatSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        var owner = tenantContext.GetOwnerUserId();
        var allowed = CanMutateSharedOrForeign
            ? db.ChatSessions.Where(s => s.Id == sessionId)
            : db.ChatSessions.Where(s => s.Id == sessionId && s.OwnerUserId == owner && s.Visibility == DocumentVisibility.PrivateOwnerOnly);
        if (!await allowed.AnyAsync(ct)) return false;
        await db.ChatMessages.Where(m => m.SessionId == sessionId).ExecuteDeleteAsync(ct);
        return await allowed.ExecuteDeleteAsync(ct) > 0;
    }

    public async Task<IReadOnlyList<StoredChatMessage>> ListChatMessagesAsync(Guid sessionId, CancellationToken ct = default)
        => await db.ChatMessages.AsNoTracking()
            .Where(m => m.SessionId == sessionId)
            .OrderBy(m => m.CreatedAtUtc)
            .ToListAsync(ct);

    public async Task SaveChatMessageAsync(StoredChatMessage message, CancellationToken ct = default)
    {
        if (message.TenantId == Guid.Empty) message.TenantId = tenantContext.TenantId;
        db.ChatMessages.Add(message);
        await db.SaveChangesAsync(ct);
    }

    public async Task SaveEvalRunAsync(EvalRun run, CancellationToken ct = default)
    {
        if (run.TenantId == Guid.Empty) run.TenantId = tenantContext.TenantId;
        db.EvalRuns.Add(run);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<EvalRun>> ListEvalRunsAsync(int limit = 20, CancellationToken ct = default)
        => await db.EvalRuns.AsNoTracking()
            .OrderByDescending(e => e.CreatedAtUtc)
            .Take(limit)
            .ToListAsync(ct);

}
