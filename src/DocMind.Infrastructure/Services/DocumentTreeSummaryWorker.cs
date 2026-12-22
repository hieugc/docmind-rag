using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.Services;

internal sealed class DocumentTreeSummaryWorker(
    IServiceScopeFactory scopes, ILogger<DocumentTreeSummaryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scanner = scopes.CreateScope();
                var pending = await scanner.ServiceProvider.GetRequiredService<IDocumentTreeStore>()
                    .ListPendingSummariesAsync(stoppingToken);
                foreach (var item in pending)
                    await RefreshAsync(item, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Unable to scan pending document summaries.");
            }
        }
    }

    private async Task RefreshAsync(PendingDocumentTree item, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<MutableTenantContext>().Set(item.TenantId, null, "System", true);
        var store = services.GetRequiredService<IDocumentTreeStore>();
        try
        {
            var snapshot = await store.GetTreeAsync(item.DocumentId, ct);
            if (snapshot is null || !snapshot.Document.SummaryPending) return;
            var summaryService = services.GetRequiredService<DocumentTreeSummaryService>();
            var nodes = await summaryService.SummarizeAsync(snapshot.Nodes, snapshot.Chunks, ct);
            await store.PublishSummariesAsync(item.DocumentId, snapshot.Document.TreeRevision, nodes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Unable to refresh summaries for document {DocumentId}.", item.DocumentId);
        }
    }
}
