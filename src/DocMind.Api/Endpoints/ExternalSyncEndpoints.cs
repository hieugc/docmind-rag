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
            ISystemSettingsProvider settingsProvider,
            CancellationToken ct) =>
        {
            var quota = await quotaService.TryConsumeRequestAsync(ct);
            if (!quota.Allowed) return EndpointHelpers.MapQuotaFailure(quota);
            var effectiveMaxDocs = await ResolveMaxLogicalDocumentsAsync(quotaService, settingsProvider, ct);

            try
            {
                var outcome = await syncService.SyncUrlAsync(request, ct, effectiveMaxDocs);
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
            catch (LogicalDocumentQuotaException ex)
            {
                return Results.Json(new { error = ex.Message, code = "document_limit_exceeded" }, statusCode: 429);
            }
        }).RequireRateLimiting("rag-api");

        routes.MapPost("/api/sync/sitemap", async (
            SyncSitemapRequest request,
            ExternalUrlSyncService syncService,
            IQuotaService quotaService,
            ISystemSettingsProvider settingsProvider,
            CancellationToken ct) =>
        {
            var quota = await quotaService.TryConsumeRequestAsync(ct);
            if (!quota.Allowed) return EndpointHelpers.MapQuotaFailure(quota);
            var effectiveMaxDocs = await ResolveMaxLogicalDocumentsAsync(quotaService, settingsProvider, ct);

            try
            {
                var outcome = await syncService.SyncSitemapAsync(request, ct, effectiveMaxDocs);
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
            catch (LogicalDocumentQuotaException ex)
            {
                return Results.Json(new { error = ex.Message, code = "document_limit_exceeded" }, statusCode: 429);
            }
        }).RequireRateLimiting("rag-api");
    }

    private static async Task<int?> ResolveMaxLogicalDocumentsAsync(
        IQuotaService quotaService,
        ISystemSettingsProvider settingsProvider,
        CancellationToken ct)
    {
        var current = await quotaService.GetCurrentQuotaAsync(ct);
        if (current is { IsBypass: false } && current.Role.Equals("Admin", StringComparison.OrdinalIgnoreCase))
            return null;
        return current?.MaxDocuments ?? (await settingsProvider.GetCurrentAsync(ct)).DefaultMaxDocumentsPerAccount;
    }
}
