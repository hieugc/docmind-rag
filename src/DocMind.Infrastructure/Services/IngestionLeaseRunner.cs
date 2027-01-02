using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Services;

internal sealed class IngestionLeaseRunner(
    IServiceScopeFactory scopes, IOptions<IngestionOptions> options, ILogger<IngestionLeaseRunner> logger) : IIngestionLeaseRunner
{
    public async Task RunAsync(IngestionLease lease, CancellationToken ct)
    {
        using var processing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var context = CreateTenantScope(lease.TenantId, lease.OwnerUserId);
        var renewal = RenewWhileRunningAsync(lease, processing);
        try
        {
            await context.ServiceProvider.GetRequiredService<DocumentIngestionService>()
                .ProcessClaimedJobAsync(lease, options.Value.StagingPath, processing.Token);
        }
        catch (OperationCanceledException) when (processing.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogInformation("Stopped processing ingestion job {JobId} after losing its lease.", lease.JobId);
        }
        finally
        {
            await processing.CancelAsync();
            await renewal;
        }
    }

    private async Task RenewWhileRunningAsync(IngestionLease lease, CancellationTokenSource processing)
    {
        var lifetime = DocumentIngestionService.DefaultLeaseDuration;
        var leaseExpiry = DateTimeOffset.UtcNow + lifetime;
        var interval = lifetime / 3;
        while (!processing.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, processing.Token);
                using var scope = CreateTenantScope(lease.TenantId, lease.OwnerUserId);
                var store = scope.ServiceProvider.GetRequiredService<IDurableIngestionStore>();
                if (await store.RenewAsync(lease, lifetime, processing.Token))
                {
                    leaseExpiry = DateTimeOffset.UtcNow + lifetime;
                    interval = lifetime / 3;
                    continue;
                }
                await processing.CancelAsync();
                break;
            }
            catch (OperationCanceledException) when (processing.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5) >= leaseExpiry)
                {
                    logger.LogWarning(ex, "Could not renew ingestion lease for {JobId} before expiry; cancelling.", lease.JobId);
                    await processing.CancelAsync();
                    break;
                }
                logger.LogWarning(ex, "Transient failure renewing ingestion lease for {JobId}; retrying.", lease.JobId);
                interval = TimeSpan.FromSeconds(2);
            }
        }
    }

    private IServiceScope CreateTenantScope(Guid tenant, string ownerUserId)
    {
        var scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<MutableTenantContext>()
            .Set(tenant, null, "System", true, ownerUserId: ownerUserId);
        return scope;
    }
}
