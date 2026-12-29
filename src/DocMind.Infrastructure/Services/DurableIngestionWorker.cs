using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Services;

internal sealed class DurableIngestionWorker(IServiceScopeFactory scopes, IIngestionLeaseRunner runner,
    IObjectStorage objects, TimeProvider clock, IOptions<IngestionOptions> options, ILogger<DurableIngestionWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(ProcessQueueAsync(stoppingToken), ReconcileAsync(stoppingToken));

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        var concurrency = Math.Clamp(options.Value.WorkerConcurrency, 1, 4);
        using var gate = new SemaphoreSlim(concurrency, concurrency);
        var inFlight = new List<Task>();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(600));
        do
        {
            try
            {
                inFlight.RemoveAll(t => t.IsCompleted);
                while (!ct.IsCancellationRequested && await gate.WaitAsync(0, ct))
                {
                    IngestionLease? lease;
                    try
                    {
                        using var scan = scopes.CreateScope();
                        lease = await scan.ServiceProvider.GetRequiredService<IDurableIngestionStore>()
                            .ClaimAsync(DocumentIngestionService.DefaultLeaseDuration, ct: ct);
                    }
                    catch
                    {
                        gate.Release();
                        throw;
                    }

                    if (lease is null)
                    {
                        gate.Release();
                        break;
                    }

                    var task = Task.Run(async () =>
                    {
                        try
                        {
                            await runner.RunAsync(lease, ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                        {
                            logger.LogWarning(ex, "Durable ingestion job {JobId} failed unexpectedly.", lease.JobId);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }, ct);
                    inFlight.Add(task);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Unable to process the durable ingestion queue.");
            }
        }
        while (await timer.WaitForNextTickAsync(ct));

        await Task.WhenAll(inFlight);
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
