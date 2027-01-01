using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore
{
    public Task<ExternalSyncSource?> FindSourceAsync(Guid notebookId, string rootUrl, CancellationToken ct = default)
        => db.ExternalSyncSources.AsNoTracking()
            .FirstOrDefaultAsync(s => s.NotebookId == notebookId && s.RootUrl == rootUrl, ct);

    public async Task<IReadOnlyList<ExternalSyncSource>> ListSourcesAsync(Guid? notebookId = null, CancellationToken ct = default)
    {
        var query = db.ExternalSyncSources.AsNoTracking().Include(s => s.Items).AsQueryable();
        if (notebookId is Guid nb)
            query = query.Where(s => s.NotebookId == nb);
        return await query.OrderByDescending(s => s.CreatedAtUtc).Take(100).ToListAsync(ct);
    }

    public async Task SaveSourceAsync(ExternalSyncSource source, CancellationToken ct = default)
    {
        source.TenantId = tenantContext.TenantId;
        var existing = await db.ExternalSyncSources.FirstOrDefaultAsync(s => s.Id == source.Id, ct);
        if (existing is null)
        {
            db.ExternalSyncSources.Add(source);
        }
        else
        {
            existing.Status = source.Status;
            existing.CheckpointUrl = source.CheckpointUrl;
            existing.LastSyncedAtUtc = source.LastSyncedAtUtc;
            existing.SyncIntervalMinutes = source.SyncIntervalMinutes;
            existing.RetentionDays = source.RetentionDays;
            existing.LastError = source.LastError;
        }
        await db.SaveChangesAsync(ct);
    }

    public Task<ExternalSyncItem?> FindItemAsync(Guid sourceId, string externalUrl, CancellationToken ct = default)
        => db.ExternalSyncItems.AsNoTracking()
            .FirstOrDefaultAsync(i => i.SourceId == sourceId && i.ExternalUrl == externalUrl, ct);

    public async Task<IReadOnlyList<ExternalSyncItem>> ListItemsBySourceAsync(Guid sourceId, CancellationToken ct = default)
        => await db.ExternalSyncItems.AsNoTracking()
            .Where(i => i.SourceId == sourceId)
            .OrderBy(i => i.ExternalUrl)
            .ToListAsync(ct);

    public async Task SaveItemAsync(ExternalSyncItem item, CancellationToken ct = default)
    {
        item.TenantId = tenantContext.TenantId;
        var existing = await db.ExternalSyncItems.FirstOrDefaultAsync(i => i.Id == item.Id, ct);
        if (existing is null)
        {
            db.ExternalSyncItems.Add(item);
        }
        else
        {
            existing.ContentHash = item.ContentHash;
            existing.DocumentId = item.DocumentId;
            existing.ContentVersion = item.ContentVersion;
            existing.Status = item.Status;
            existing.LastSyncedAtUtc = item.LastSyncedAtUtc;
            existing.LastError = item.LastError;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<ExternalSyncSource>> ListDueSourcesForSchedulerAsync(
        DateTimeOffset nowUtc, int maxBatch = 20, CancellationToken ct = default)
    {
        var limit = Math.Clamp(maxBatch, 1, 100);
        // Scheduler runs cross-tenant; each returned source is later executed inside an isolated tenant scope.
        var candidates = await db.ExternalSyncSources
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.Status == ExternalSourceStatus.Active || s.Status == ExternalSourceStatus.Partial)
            .OrderBy(s => s.LastSyncedAtUtc ?? DateTimeOffset.MinValue)
            .Take(limit * 4)
            .ToListAsync(ct);

        return candidates
            .Where(s =>
            {
                if (s.Status == ExternalSourceStatus.Partial && !string.IsNullOrWhiteSpace(s.CheckpointUrl))
                    return true;
                var interval = TimeSpan.FromMinutes(Math.Clamp(s.SyncIntervalMinutes, 15, 43_200));
                return s.LastSyncedAtUtc is null || s.LastSyncedAtUtc.Value + interval <= nowUtc;
            })
            .Take(limit)
            .ToArray();
    }

    public async Task<int> PruneExpiredSyncItemsAsync(
        DateTimeOffset nowUtc, int maxBatch = 50, CancellationToken ct = default)
    {
        var limit = Math.Clamp(maxBatch, 1, 200);
        var sources = await db.ExternalSyncSources
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(s => s.Items)
            .ToListAsync(ct);

        var pruned = 0;
        foreach (var source in sources)
        {
            if (pruned >= limit) break;
            var cutoff = nowUtc - TimeSpan.FromDays(Math.Clamp(source.RetentionDays, 1, 365));
            foreach (var item in source.Items)
            {
                if (pruned >= limit) break;
                if (item.Status == ExternalSourceStatus.Active) continue;
                var referenceTime = item.LastSyncedAtUtc ?? source.CreatedAtUtc;
                if (referenceTime > cutoff) continue;

                if (item.DocumentId is Guid docId)
                {
                    await db.Documents
                        .IgnoreQueryFilters()
                        .Where(d => d.TenantId == source.TenantId && d.Id == docId && d.DeletedFromWorkspaceAtUtc == null)
                        .ExecuteUpdateAsync(u => u
                            .SetProperty(d => d.DeletedFromWorkspaceAtUtc, nowUtc)
                            .SetProperty(d => d.IsSelected, false), ct);
                }

                await db.ExternalSyncItems
                    .IgnoreQueryFilters()
                    .Where(i => i.TenantId == source.TenantId && i.Id == item.Id)
                    .ExecuteDeleteAsync(ct);
                pruned++;
            }
        }

        return pruned;
    }
}
