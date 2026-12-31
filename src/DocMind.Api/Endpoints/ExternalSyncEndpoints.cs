using DocMind.Application.Abstractions;
using DocMind.Application.Services;

namespace DocMind.Api.Endpoints;

public static class ExternalSyncEndpoints
{
    public static void MapExternalSyncEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/sync/sources", async (
            Guid? notebookId,
            IExternalSyncStore syncStore,
            CancellationToken ct) =>
        {
            var sources = await syncStore.ListSourcesAsync(notebookId, ct);
            return Results.Ok(sources.Select(s => new
            {
                s.Id,
                s.NotebookId,
                kind = s.Kind.ToString(),
                s.RootUrl,
                s.AllowedHost,
                status = s.Status.ToString(),
                s.CheckpointUrl,
                s.LastSyncedAtUtc,
                s.SyncIntervalMinutes,
                s.RetentionDays,
                s.LastError,
                items = s.Items.Select(i => new
                {
                    i.Id,
                    i.ExternalUrl,
                    i.DocumentId,
                    i.ContentVersion,
                    status = i.Status.ToString(),
                    i.LastSyncedAtUtc,
                    i.LastError
                })
            }));
        });

        routes.MapPost("/api/sync/url", async (
            SyncUrlRequest request,
            ExternalUrlSyncService syncService,
            IQuotaService quotaService,
            CancellationToken ct) =>
        {
            var quota = await quotaService.TryConsumeRequestAsync(ct);
            if (!quota.Allowed) return EndpointHelpers.MapQuotaFailure(quota);

            try
            {
                var outcome = await syncService.SyncUrlAsync(request, ct);
                return Results.Ok(outcome);
            }
            catch (SsrfBlockedException ex)
            {
                return Results.BadRequest(new { error = ex.Message, code = "ssrf_blocked" });
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { error = ex.Message, code = "invalid_external_content" });
            }
        }).RequireRateLimiting("rag-api");

        routes.MapPost("/api/sync/sitemap", async (
            SyncSitemapRequest request,
            ExternalUrlSyncService syncService,
            IQuotaService quotaService,
            CancellationToken ct) =>
        {
            var quota = await quotaService.TryConsumeRequestAsync(ct);
            if (!quota.Allowed) return EndpointHelpers.MapQuotaFailure(quota);

            try
            {
                var outcome = await syncService.SyncSitemapAsync(request, ct);
                return Results.Ok(outcome);
            }
            catch (SsrfBlockedException ex)
            {
                return Results.BadRequest(new { error = ex.Message, code = "ssrf_blocked" });
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { error = ex.Message, code = "invalid_external_content" });
            }
        }).RequireRateLimiting("rag-api");
    }
}
