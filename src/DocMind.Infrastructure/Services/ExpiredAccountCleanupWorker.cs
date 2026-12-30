using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Services;

internal sealed class ExpiredAccountCleanupWorker(
    IServiceScopeFactory scopes,
    IOptions<AuthOptions> authOptions,
    ILogger<ExpiredAccountCleanupWorker> logger,
    TimeProvider? timeProvider = null,
    IOptions<EmbeddingOptions>? embeddingOptions = null,
    IOptions<IngestionOptions>? ingestionOptions = null) : BackgroundService
{
    private const int CachePruneBatchSize = 1000;
    private const int MaxCachePruneBatchesPerTick = 20;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalMinutes = Math.Clamp(authOptions.Value.ExpiredAccountCleanupIntervalMinutes, 1, 24 * 60);
        await RunMaintenancePassAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunMaintenancePassAsync(stoppingToken);
        }
    }

    internal async Task RunMaintenancePassAsync(CancellationToken ct)
    {
        if (authOptions.Value.Mode.Equals("Enforced", StringComparison.OrdinalIgnoreCase))
            await RunPurgePassAsync(ct);

        await RunCacheCleanupPassAsync(ct);
    }

    internal async Task<(int EmbeddingPruned, int OcrPruned)> RunCacheCleanupPassAsync(CancellationToken ct)
    {
        var embTtlDays = Math.Clamp(embeddingOptions?.Value.CacheTtlDays ?? 30, 1, 365);
        var ocrTtlDays = Math.Clamp(ingestionOptions?.Value.OcrCacheTtlDays ?? 30, 1, 365);
        var now = _time.GetUtcNow();
        var embCutoff = now - TimeSpan.FromDays(embTtlDays);
        var ocrCutoff = now - TimeSpan.FromDays(ocrTtlDays);

        var embTotal = 0;
        var ocrTotal = 0;
        try
        {
            using var scope = scopes.CreateScope();
            var embCache = scope.ServiceProvider.GetService<IEmbeddingCacheStore>();
            if (embCache is not null)
            {
                for (var batch = 0; batch < MaxCachePruneBatchesPerTick; batch++)
                {
                    ct.ThrowIfCancellationRequested();
                    var deleted = await embCache.PruneExpiredBatchAsync(embCutoff, CachePruneBatchSize, ct);
                    embTotal += deleted;
                    if (deleted < CachePruneBatchSize) break;
                }
            }

            var ocrCache = scope.ServiceProvider.GetService<IOcrCacheStore>();
            if (ocrCache is not null)
            {
                for (var batch = 0; batch < MaxCachePruneBatchesPerTick; batch++)
                {
                    ct.ThrowIfCancellationRequested();
                    var deleted = await ocrCache.PruneExpiredBatchAsync(ocrCutoff, CachePruneBatchSize, ct);
                    ocrTotal += deleted;
                    if (deleted < CachePruneBatchSize) break;
                }
            }

            if (embTotal > 0 || ocrTotal > 0)
            {
                logger.LogInformation(
                    "Pruned expired cache rows: {EmbeddingPruned} embedding_cache_entries, {OcrPruned} ocr_cache_entries.",
                    embTotal, ocrTotal);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Unable to prune expired cache entries.");
        }

        return (embTotal, ocrTotal);
    }

    internal async Task<int> RunPurgePassAsync(CancellationToken ct)
    {
        var opts = authOptions.Value;
        var grace = TimeSpan.FromHours(Math.Max(0, opts.ExpiredAccountPurgeGraceHours));
        var expiredBeforeUtc = _time.GetUtcNow() - grace;

        try
        {
            using var scanScope = scopes.CreateScope();
            var lifecycleStore = scanScope.ServiceProvider.GetRequiredService<IAccountLifecycleStore>();
            var objects = scanScope.ServiceProvider.GetRequiredService<IObjectStorage>();
            var pageStorage = scanScope.ServiceProvider.GetRequiredService<IOcrPageStorage>();

            var candidates = await lifecycleStore.ListExpiredRecruiterAccountIdsForPurgeAsync(
                expiredBeforeUtc,
                opts.DemoTenantId,
                ct);

            var purgedAccounts = 0;
            foreach (var accountId in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var result = await lifecycleStore.PurgeRecruiterTenantDataAsync(
                        accountId,
                        opts.DemoTenantId,
                        revokeAccount: true,
                        expiredBeforeUtc,
                        ct);
                    if (result is null) continue;

                    await AccountPurgeStorage.DeleteAsync(result, objects, pageStorage, lifecycleStore, ct);
                    purgedAccounts++;
                    logger.LogInformation(
                        "Purged expired recruiter account {AccountId} (Tenant {TenantId}): {Documents} docs, {Notebooks} notebooks, {Sessions} sessions.",
                        result.AccountId,
                        result.TenantId,
                        result.DeletedDocuments,
                        result.DeletedNotebooks,
                        result.DeletedSessions);
                }
                catch (ProtectedAccountPurgeException ex)
                {
                    logger.LogWarning(ex, "Skipped protected account {AccountId} during expiration cleanup.", accountId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Failed to purge expired account {AccountId}.", accountId);
                }
            }

            return purgedAccounts;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Unable to scan expired recruiter accounts for purge.");
            return 0;
        }
    }
}
