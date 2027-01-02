using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Services;

/// <summary>
/// Periodic background scheduler for N7 external URL &amp; XML sitemap sources.
/// Runs due syncs inside isolated per-source tenant scopes and prunes expired non-active items
/// past their configured <see cref="ExternalSyncSource.RetentionDays"/>.
/// </summary>
internal sealed class ExternalSyncWorker(
    IServiceScopeFactory scopes,
    IOptions<IngestionOptions> ingestionOptions,
    ILogger<ExternalSyncWorker> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!ingestionOptions.Value.ExternalSyncWorkerEnabled)
            return;

        var intervalMinutes = Math.Clamp(ingestionOptions.Value.ExternalSyncPollIntervalMinutes, 1, 24 * 60);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunMaintenancePassAsync(stoppingToken);
        }
    }

    internal async Task<(int SyncedSources, int PrunedItems)> RunMaintenancePassAsync(CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        var synced = 0;
        var pruned = 0;

        IReadOnlyList<ExternalSyncSource> dueSources;
        try
        {
            using var discoveryScope = scopes.CreateScope();
            var store = discoveryScope.ServiceProvider.GetRequiredService<IExternalSyncStore>();
            dueSources = await store.ListDueSourcesForSchedulerAsync(now, maxBatch: 20, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "ExternalSyncWorker failed to list due sources.");
            return (0, 0);
        }

        foreach (var source in dueSources)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var tenantScope = scopes.CreateScope();
                var db = tenantScope.ServiceProvider.GetService<DocMindDbContext>();
                var nbOwner = db is not null
                    ? await db.Notebooks.IgnoreQueryFilters().AsNoTracking()
                        .Where(n => n.Id == source.NotebookId)
                        .Select(n => n.OwnerUserId)
                        .FirstOrDefaultAsync(ct)
                    : null;
                tenantScope.ServiceProvider.GetRequiredService<MutableTenantContext>()
                    .Set(source.TenantId, null, "System", true, ownerUserId: nbOwner);
                int? accountMaxDocs = null;
                if (db is not null)
                {
                    var acct = await db.ProvisionedAccounts.AsNoTracking()
                        .FirstOrDefaultAsync(a => a.TenantId == source.TenantId && !a.IsRevoked, ct);
                    if (acct is not null && acct.Role != AccountRole.Admin)
                        accountMaxDocs = acct.MaxDocuments;
                }
                var syncService = tenantScope.ServiceProvider.GetRequiredService<ExternalUrlSyncService>();

                if (source.Kind == ExternalSourceKind.Sitemap)
                {
                    await syncService.SyncSitemapAsync(new SyncSitemapRequest(
                        source.RootUrl,
                        source.NotebookId,
                        MaxItems: 25,
                        ResetCheckpoint: false,
                        SyncIntervalMinutes: source.SyncIntervalMinutes,
                        RetentionDays: source.RetentionDays), ct, accountMaxDocs);
                }
                else
                {
                    await syncService.SyncUrlAsync(new SyncUrlRequest(
                        source.RootUrl,
                        source.NotebookId,
                        SyncIntervalMinutes: source.SyncIntervalMinutes,
                        RetentionDays: source.RetentionDays), ct, accountMaxDocs);
                }

                synced++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "ExternalSyncWorker failed to sync source {SourceId} ({Kind}) for tenant {TenantId}.",
                    source.Id, source.Kind, source.TenantId);
            }
        }

        try
        {
            using var pruneScope = scopes.CreateScope();
            var store = pruneScope.ServiceProvider.GetRequiredService<IExternalSyncStore>();
            pruned = await store.PruneExpiredSyncItemsAsync(now, maxBatch: 50, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "ExternalSyncWorker failed to prune expired external sync items.");
        }

        return (synced, pruned);
    }
}
