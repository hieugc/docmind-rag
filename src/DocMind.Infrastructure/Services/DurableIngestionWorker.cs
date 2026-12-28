using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.Services;

internal sealed class DurableIngestionWorker(IServiceScopeFactory scopes, IIngestionLeaseRunner runner,
    IObjectStorage objects, TimeProvider clock, ILogger<DurableIngestionWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(ProcessQueueAsync(stoppingToken), ReconcileAsync(stoppingToken));

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(600));
        do
        {
            try
            {
                IngestionLease? lease;
                do
                {
                    using var scan = scopes.CreateScope();
                    lease = await scan.ServiceProvider.GetRequiredService<IDurableIngestionStore>()
                        .ClaimAsync(DocumentIngestionService.DefaultLeaseDuration, ct: ct);
                    if (lease is not null) await runner.RunAsync(lease, ct);
                }
                while (lease is not null && !ct.IsCancellationRequested);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Unable to process the durable ingestion queue.");
            }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task ReconcileAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                using var scan = scopes.CreateScope();
                var durableStore = scan.ServiceProvider.GetRequiredService<IDurableIngestionStore>();
                var uploads = await durableStore.ListUnfinishedUploadsAsync(clock.GetUtcNow().AddMinutes(-5), ct);
                foreach (var item in uploads)
                {
                    using var scope = TenantScope(item.TenantId);
                    await scope.ServiceProvider.GetRequiredService<DocumentIngestionService>().ReconcileUploadAsync(item, ct);
                }

                var deletions = await durableStore.ListObjectDeletionsAsync(ct);
                foreach (var deletion in deletions)
                {
                    // Give a cancelled uploader or expired handler time to finish disposing any in-flight object writes.
                    if (deletion.CreatedAtUtc > clock.GetUtcNow().AddMinutes(-2)) continue;
                    using var scope = TenantScope(deletion.TenantId);
                    await objects.DeletePrefixAsync(DocumentObjectKeys.Prefix(deletion.TenantId, deletion.DocumentId), ct);
                    await scope.ServiceProvider.GetRequiredService<IOcrPageStorage>()
                        .DeleteDocumentPagesAsync(deletion.DocumentId, ct);
                    await scope.ServiceProvider.GetRequiredService<IDurableIngestionStore>()
                        .MarkObjectDeletionCompleteAsync(deletion.DocumentId, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Unable to reconcile ingestion objects.");
            }
        }
    }

    private IServiceScope TenantScope(Guid tenant)
    {
        var scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(tenant, null, "System", true);
        return scope;
    }
}
