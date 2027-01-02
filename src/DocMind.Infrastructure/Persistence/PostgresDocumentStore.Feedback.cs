using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore : IChatFeedbackStore
{
    public async Task<Guid?> SaveVoteAsync(
        Guid messageId, bool positive, string? comment, DateTimeOffset now, CancellationToken ct)
    {
        var owner = tenantContext.GetOwnerUserId();
        // Check tenant + session ownership and upsert together so concurrent first votes keep a single stable ID.
        var result = await db.Database.SqlQuery<Guid>($"""
            INSERT INTO chat_feedback ("Id", "TenantId", "MessageId", "IsPositive", "Comment", "UpdatedAtUtc")
            SELECT {Guid.NewGuid()}, m."TenantId", m."Id", {positive}, {comment}, {now}
            FROM chat_messages AS m
            INNER JOIN chat_sessions AS s ON s."Id" = m."SessionId" AND s."TenantId" = m."TenantId"
            WHERE m."Id" = {messageId}
              AND m."TenantId" = {tenantContext.TenantId}
              AND (s."OwnerUserId" = {owner} OR s."Visibility" = {(int)DocumentVisibility.TenantShared})
              AND m."Role" = 'assistant'
            ON CONFLICT ("TenantId", "MessageId") DO UPDATE SET
                "IsPositive" = EXCLUDED."IsPositive", "Comment" = EXCLUDED."Comment",
                "UpdatedAtUtc" = EXCLUDED."UpdatedAtUtc"
            RETURNING "Id" AS "Value"
            """).ToListAsync(ct);
        return result.Count == 0 ? null : result.Single();
    }

    public async Task<IReadOnlyList<FeedbackSample>> ListFeedbackAsync(Guid[]? selected, int limit, CancellationToken ct,
        Guid? notebookId = null, bool? positive = null)
    {
        var votes = db.ChatFeedbacks.AsNoTracking();
        if (selected is not null) votes = votes.Where(f => selected.Contains(f.Id));
        if (positive is bool isPositive) votes = votes.Where(f => f.IsPositive == isPositive);
        var samples =
            from vote in votes
            join answer in db.ChatMessages on vote.MessageId equals answer.Id
            join session in db.ChatSessions on answer.SessionId equals session.Id
            where answer.Role == "assistant" && (!notebookId.HasValue || session.NotebookId == notebookId.Value)
            orderby vote.UpdatedAtUtc descending, vote.Id
            select new FeedbackSample(vote.Id, answer.Id, session.Id, session.NotebookId,
                vote.IsPositive ? "up" : "down", vote.Comment, vote.UpdatedAtUtc,
                db.ChatMessages.Where(q => q.Id == answer.InReplyToId && q.Role == "user" && q.SessionId == session.Id)
                    .Select(q => q.Content).FirstOrDefault());
        return await samples.Take(Math.Clamp(limit, 1, 100)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<FeedbackSample>> ListAdminFeedbackAsync(
        Guid? tenantId, Guid? notebookId, bool? positive, int limit, CancellationToken ct)
    {
        var votes = db.ChatFeedbacks.IgnoreQueryFilters().AsNoTracking();
        if (tenantId.HasValue) votes = votes.Where(f => f.TenantId == tenantId.Value);
        if (positive is bool isPositive) votes = votes.Where(f => f.IsPositive == isPositive);
        var samples =
            from vote in votes
            join answer in db.ChatMessages.IgnoreQueryFilters() on vote.MessageId equals answer.Id
            join session in db.ChatSessions.IgnoreQueryFilters() on answer.SessionId equals session.Id
            where answer.Role == "assistant" && (!notebookId.HasValue || session.NotebookId == notebookId.Value)
            orderby vote.UpdatedAtUtc descending, vote.Id
            select new FeedbackSample(vote.Id, answer.Id, session.Id, session.NotebookId,
                vote.IsPositive ? "up" : "down", vote.Comment, vote.UpdatedAtUtc,
                db.ChatMessages.IgnoreQueryFilters()
                    .Where(q => q.Id == answer.InReplyToId && q.Role == "user" && q.SessionId == session.Id)
                    .Select(q => q.Content).FirstOrDefault());
        return await samples.Take(Math.Clamp(limit, 1, 200)).ToListAsync(ct);
    }

    public async Task<IReadOnlyDictionary<Guid, MessageFeedback>> ListMessageFeedbackAsync(
        IReadOnlyCollection<Guid> messageIds, CancellationToken ct)
    {
        if (messageIds.Count == 0) return new Dictionary<Guid, MessageFeedback>();
        var ids = messageIds.ToArray();
        return await db.ChatFeedbacks.AsNoTracking()
            .Where(vote => vote.TenantId == tenantContext.TenantId && ids.Contains(vote.MessageId))
            .Select(vote => new { vote.MessageId, Feedback = new MessageFeedback(vote.Id,
                vote.IsPositive ? "up" : "down", vote.Comment, vote.UpdatedAtUtc) })
            .ToDictionaryAsync(row => row.MessageId, row => row.Feedback, ct);
    }

    public async Task<bool> HasSourcesAsync(Guid notebookId, string[] files, CancellationToken ct)
    {
        var names = files.Distinct(StringComparer.Ordinal).ToArray();
        var count = await db.Documents.Where(d => d.NotebookId == notebookId && d.Status == DocumentStatus.Indexed
                && d.IsActive && d.DeletedFromWorkspaceAtUtc == null && names.Contains(d.FileName))
            .Select(d => d.FileName).Distinct().CountAsync(ct);
        return count == names.Length;
    }
}
