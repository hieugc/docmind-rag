using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.Services;

internal sealed class DocumentTreeSummaryWorker(
    IServiceScopeFactory scopes,
    ILogger<DocumentTreeSummaryWorker> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private DateTimeOffset _cooldownUntilUtc = DateTimeOffset.MinValue;
    private int _rateLimitStreak;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunPendingPassAsync(stoppingToken);
        }
    }

    internal async Task<bool> RunPendingPassAsync(CancellationToken ct)
    {
        if (_time.GetUtcNow() < _cooldownUntilUtc)
            return false;

        try
        {
            using var scanner = scopes.CreateScope();
            var pending = await scanner.ServiceProvider.GetRequiredService<IDocumentTreeStore>()
                .ListPendingSummariesAsync(ct);
            if (pending.Count == 0)
            {
                var db = scanner.ServiceProvider.GetService<DocMindDbContext>();
                var deferredByActiveTenantJob = db is not null && await db.Documents.IgnoreQueryFilters().AsNoTracking()
                    .AnyAsync(d => d.SummaryPending
                        && d.Status == DocumentStatus.Indexed
                        && d.DeletedFromWorkspaceAtUtc == null
                        && db.IngestionJobs.IgnoreQueryFilters().Any(j =>
                            j.TenantId == d.TenantId
                            && (j.Status == IngestionJobStatus.Queued || j.Status == IngestionJobStatus.Processing)), ct);
                return !deferredByActiveTenantJob;
            }
            foreach (var item in pending)
            {
                if (!await RefreshAsync(item, ct))
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Unable to scan pending document summaries.");
            return false;
        }
    }

    private async Task<bool> RefreshAsync(PendingDocumentTree item, CancellationToken ct)
    {
        using var _ = OcrIngestionScope.Begin(item.TenantId, accountId: null);
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<MutableTenantContext>()
            .Set(item.TenantId, null, "System", true, ownerUserId: item.OwnerUserId);
        var store = services.GetRequiredService<IDocumentTreeStore>();
        try
        {
            var snapshot = await store.GetTreeAsync(item.DocumentId, ct);
            if (snapshot is null || !snapshot.Document.SummaryPending) return true;
            var summaryService = services.GetRequiredService<DocumentTreeSummaryService>();
            var resolver = services.GetService<IEmbeddingTargetResolver>();
            var pinned = resolver is not null ? await resolver.PinAsync(ct) : null;
            var nodes = await summaryService.SummarizeAsync(
                snapshot.Nodes, snapshot.Chunks, ct, pinned?.Generator, pinned?.Policy);
            await store.PublishSummariesAsync(item.DocumentId, snapshot.Document.TreeRevision, nodes, ct);
            _rateLimitStreak = 0;
            _cooldownUntilUtc = DateTimeOffset.MinValue;
            return true;
        }
        catch (Exception ex) when ((ex is not OperationCanceledException || !ct.IsCancellationRequested)
            && (RetryPolicy.IsRateLimitedOrOverloaded(ex) || RetryPolicy.IsDailyQuotaExhausted(ex)))
        {
            _rateLimitStreak++;
            var cooldown = RetryPolicy.IsDailyQuotaExhausted(ex)
                ? TimeSpan.FromMinutes(10)
                : RetryPolicy.TryGetRetryAfter(ex, _time)
                    ?? TimeSpan.FromSeconds(Math.Min(120, 15 * (1 << Math.Clamp(_rateLimitStreak - 1, 0, 3))));
            _cooldownUntilUtc = _time.GetUtcNow() + cooldown;
            await ReleaseSummaryLeaseAsync(services, item.DocumentId, incrementAttempt: false, ct);
            logger.LogWarning(ex,
                "Rate limited while refreshing summaries for document {DocumentId}; cooling down for {CooldownSeconds:F1}s.",
                item.DocumentId, cooldown.TotalSeconds);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await ReleaseSummaryLeaseAsync(services, item.DocumentId, incrementAttempt: true, ct);
            logger.LogWarning(ex, "Unable to refresh summaries for document {DocumentId}.", item.DocumentId);
            return true;
        }
    }

    private static async Task ReleaseSummaryLeaseAsync(
        IServiceProvider services, Guid documentId, bool incrementAttempt, CancellationToken ct)
    {
        var db = services.GetService<DocMindDbContext>();
        if (db is null) return;
        await db.Documents.Where(d => d.Id == documentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.SummaryLeaseId, (Guid?)null)
                .SetProperty(d => d.SummaryLockedUntilUtc, (DateTimeOffset?)null)
                .SetProperty(d => d.SummaryAttempts, d => incrementAttempt ? d.SummaryAttempts + 1 : d.SummaryAttempts), ct);
    }
}
