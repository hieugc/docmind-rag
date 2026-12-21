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
        using var context = CreateTenantScope(lease.TenantId);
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
        using var timer = new PeriodicTimer(lifetime / 3);
        try
        {
            while (await timer.WaitForNextTickAsync(processing.Token))
            {
                using var scope = CreateTenantScope(lease.TenantId);
                var store = scope.ServiceProvider.GetRequiredService<IDurableIngestionStore>();
                if (await store.RenewAsync(lease, lifetime, processing.Token)) continue;
                await processing.CancelAsync();
                break;
            }
        }
        catch (OperationCanceledException) when (processing.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not renew ingestion lease for {JobId}.", lease.JobId);
            await processing.CancelAsync();
        }
    }

    private IServiceScope CreateTenantScope(Guid tenant)
    {
        var scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(tenant, null, "System", true);
        return scope;
    }
}
