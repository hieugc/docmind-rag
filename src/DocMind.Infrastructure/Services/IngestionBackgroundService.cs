using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.Services;

public sealed class IngestionBackgroundService(
    IServiceScopeFactory scopeFactory,
    IngestionQueue queue,
    ILogger<IngestionBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverPendingJobsAsync(stoppingToken);

        await foreach (var item in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var mutable = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
                mutable.Set(item.TenantId, accountId: null, role: "System", isAuthenticated: true);

                var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
                await ingestion.ProcessStagedJobAsync(item.JobId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error processing ingestion job {JobId}", item.JobId);
            }
        }
    }

    private async Task RecoverPendingJobsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
            var pending = await store.ListPendingJobsAsync(ct);
            foreach (var job in pending)
            {
                await queue.EnqueueAsync(new QueuedIngestionItem(job.Id, job.TenantId), ct);
            }
            if (pending.Count > 0)
            {
                logger.LogInformation("Recovered {Count} pending ingestion job(s) on startup.", pending.Count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to scan pending ingestion jobs on startup.");
        }
    }
}
