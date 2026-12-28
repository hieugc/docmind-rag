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
    TimeProvider? timeProvider = null) : BackgroundService
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!authOptions.Value.Mode.Equals("Enforced", StringComparison.OrdinalIgnoreCase)) return;
        var intervalMinutes = Math.Clamp(authOptions.Value.ExpiredAccountCleanupIntervalMinutes, 1, 24 * 60);
        await RunPurgePassAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunPurgePassAsync(stoppingToken);
        }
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
