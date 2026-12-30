using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocMind.Api.Endpoints;

public static class AdminOcrInspectorEndpoints
{
    public static void MapAdminOcrInspectorEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/ocr-inspector/documents", async (
            Guid? tenantId,
            Guid? notebookId,
            string? status,
            IAdminOcrInspectorStore inspector,
            CancellationToken ct) =>
        {
            var data = await inspector.ListInspectorDocumentsAsync(tenantId, notebookId, status, ct);
            return Results.Ok(new
            {
                tenantIds = data.TenantIds,
                notebooks = data.Notebooks,
                documents = data.Documents.Select(d => new
                {
                    d.DocumentId,
                    d.TenantId,
                    d.NotebookId,
                    d.NotebookTitle,
                    d.FileName,
                    d.ContentType,
                    d.FileSizeBytes,
                    d.DocumentStatus,
                    d.Version,
                    d.IsActive,
                    d.ChunkCount,
                    d.CreatedAtUtc,
                    d.JobId,
                    d.JobStatus,
                    d.Attempts,
                    d.ProcessedPages,
                    d.TotalPages,
                    d.ErrorMessage,
                    routes = string.IsNullOrWhiteSpace(d.RouteSummaryJson)
                        ? null
                        : JsonSerializer.Deserialize<PdfRouteSummary>(d.RouteSummaryJson),
                    layoutStats = string.IsNullOrWhiteSpace(d.LayoutStatsJson)
                        ? null
                        : JsonSerializer.Deserialize<PdfLayoutStats>(d.LayoutStatsJson),
                    d.JobCompletedAtUtc,
                    d.StartStage,
                    d.CurrentStage,
                    stages = PdfStageProgressTracker.Parse(d.StageProgressJson),
                    d.IsWorkspaceDeleted,
                    d.DeletedFromWorkspaceAtUtc
                })
            });
        });

        app.MapGet("/api/admin/ocr-inspector/documents/{documentId:guid}/pages/{pageNumber:int}", async (
            Guid documentId,
            int pageNumber,
            IAdminOcrInspectorStore inspector,
            IOcrPageDiagnosticsStore diagnosticsStore,
            ISystemSettingsProvider settingsProvider,
            IOptions<IngestionOptions> limits,
            CancellationToken ct) =>
        {
            if (pageNumber < 1)
                return Results.BadRequest(new { error = "Page number must be >= 1." });

            var found = await inspector.GetInspectorDocumentAsync(documentId, ct);
            if (found is null)
                return Results.NotFound();

            var (doc, notebook, latestJob, allChunks) = found.Value;
            var pageChunks = allChunks.Where(c => c.PageNumber == pageNumber).ToArray();
            var diagPages = await diagnosticsStore.ListDiagnosticPagesAsync(doc.TenantId, doc.Id, ct);
            var storedOcrPages = await diagnosticsStore.ListStoredOcrPagesAsync(doc.TenantId, doc.Id, doc.AssetAttemptId, ct);
            var chunkPages = allChunks.Where(c => c.PageNumber.HasValue).Select(c => c.PageNumber!.Value);
            var jobPages = latestJob?.TotalPages is int total && total > 0 ? Enumerable.Range(1, total) : [];
            var availablePages = diagPages.Concat(storedOcrPages).Concat(chunkPages).Concat(jobPages)
                .Distinct().Order().ToArray();
            if (availablePages.Length == 0) availablePages = [1];

            var effective = await settingsProvider.GetCurrentAsync(ct);
            var diag = await diagnosticsStore.GetPageDiagnosticsAsync(doc.TenantId, doc.Id, pageNumber, ct);
            var isSynthesized = diag is null;
            diag ??= SynthesizeFromChunks(doc, latestJob, pageNumber, pageChunks, limits.Value.LayoutModelPath, effective);
            if (diag.RenderScalePx is null)
                diag = diag with { RenderScalePx = effective.RenderScalePx };

            var hasPreview = false;
            var previewAttempt = await diagnosticsStore.OpenPreviewAsync(doc.TenantId, doc.Id, doc.AssetAttemptId, pageNumber, ct);
            if (previewAttempt is { } read)
            {
                hasPreview = true;
                await read.Read.DisposeAsync();
            }

            var routeSummary = string.IsNullOrWhiteSpace(latestJob?.RouteSummaryJson)
                ? null
                : JsonSerializer.Deserialize<PdfRouteSummary>(latestJob.RouteSummaryJson);
            var layoutStats = string.IsNullOrWhiteSpace(latestJob?.LayoutStatsJson)
                ? null
                : JsonSerializer.Deserialize<PdfLayoutStats>(latestJob.LayoutStatsJson);

            return Results.Ok(new
            {
                document = new
                {
                    documentId = doc.Id,
                    doc.TenantId,
                    doc.NotebookId,
                    notebookTitle = notebook.Title,
                    doc.FileName,
                    doc.ContentType,
                    doc.FileSizeBytes,
                    documentStatus = doc.Status.ToString(),
                    doc.Version,
                    doc.IsActive,
                    doc.ChunkCount,
                    doc.CreatedAtUtc,
                    jobId = latestJob?.Id,
                    jobStatus = latestJob?.Status.ToString(),
                    attempts = latestJob?.Attempts ?? 0,
                    processedPages = latestJob?.ProcessedPages ?? 0,
                    totalPages = latestJob?.TotalPages ?? availablePages.Length,
                    errorMessage = latestJob?.ErrorMessage ?? doc.ErrorMessage,
                    routes = routeSummary?.Routes,
                    reviewPages = routeSummary?.ReviewPages,
                    layoutStats,
                    jobCompletedAtUtc = latestJob?.CompletedAtUtc,
                    startStage = latestJob?.StartStage,
                    currentStage = latestJob?.CurrentStage,
                    stages = PdfStageProgressTracker.Parse(latestJob?.StageProgressJson),
                    isWorkspaceDeleted = doc.DeletedFromWorkspaceAtUtc.HasValue,
                    deletedFromWorkspaceAtUtc = doc.DeletedFromWorkspaceAtUtc
                },
                pageNumber,
                availablePages,
                hasPreview,
                isSynthesized,
                pageDiagnostics = diag,
                chunks = pageChunks.Select(c => new
                {
                    c.Id,
                    c.DocumentId,
                    c.ChunkIndex,
                    c.Content,
                    c.SectionTitle,
                    c.PageNumber,
                    c.TokenEstimate,
                    c.IsOcr,
                    c.OcrConfidence,
                    c.NeedsReview,
                    sourceMeta = DocumentSourceMeta.Deserialize(c.SourceMetaJson)
                })
            });
        });

        app.MapGet("/api/admin/ocr-inspector/documents/{documentId:guid}/pages/{pageNumber:int}/preview", async (
            Guid documentId,
            int pageNumber,
            HttpContext http,
            IAdminOcrInspectorStore inspector,
            IOcrPageDiagnosticsStore diagnosticsStore,
            CancellationToken ct) =>
        {
            if (pageNumber < 1)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var found = await inspector.GetInspectorDocumentAsync(documentId, ct);
            if (found is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var doc = found.Value.Document;
            var preview = await diagnosticsStore.OpenPreviewAsync(doc.TenantId, doc.Id, doc.AssetAttemptId, pageNumber, ct);
            if (preview is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await using var read = preview.Value.Read;
            http.Response.ContentType = preview.Value.Mime;
            http.Response.ContentLength = read.Length;
            EndpointHelpers.SetPrivateContentHeaders(http.Response);
            await read.Stream.CopyToAsync(http.Response.Body, ct);
        });

        app.MapPost("/api/admin/ocr-inspector/documents/{documentId:guid}/pages/{pageNumber:int}/re-ocr", async (
            Guid documentId,
            int pageNumber,
            HttpContext httpContext,
            IAdminOcrInspectorStore inspector,
            MutableTenantContext mutableTenant,
            DocumentIngestionService ingestion,
            CancellationToken ct) =>
        {
            if (pageNumber < 1)
                return Results.BadRequest(new { error = "Page number must be >= 1." });

            var found = await inspector.GetInspectorDocumentAsync(documentId, ct);
            if (found is null)
                return Results.NotFound();

            var doc = found.Value.Document;
            using var _ = BeginAdminTenantScope(httpContext, mutableTenant, doc.TenantId);
            try
            {
                var result = await ingestion.ReOcrPageAsync(doc.Id, pageNumber, ct);
                if (result is null)
                    return Results.NotFound(new { error = $"No stored OCR images found for document {doc.Id} page {pageNumber}." });

                return Results.Ok(new
                {
                    result.DocumentId,
                    result.PageNumber,
                    result.Confidence,
                    result.NeedsReview,
                    chunks = result.UpdatedChunks.Select(c => new
                    {
                        c.Id,
                        c.DocumentId,
                        c.ChunkIndex,
                        c.Content,
                        c.SectionTitle,
                        c.PageNumber,
                        c.TokenEstimate,
                        c.IsOcr,
                        c.OcrConfidence,
                        c.NeedsReview,
                        sourceMeta = DocumentSourceMeta.Deserialize(c.SourceMetaJson)
                    })
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return EndpointHelpers.MapReOcrException(ex);
            }
        }).RequireRateLimiting("rag-api");

        app.MapPost("/api/admin/ocr-inspector/documents/{documentId:guid}/reprocess", async (
            Guid documentId,
            string? fromStage,
            HttpContext httpContext,
            IAdminOcrInspectorStore inspector,
            MutableTenantContext mutableTenant,
            DocumentIngestionService ingestion,
            IOptions<IngestionOptions> limits,
            CancellationToken ct) =>
        {
            if (!IngestionStageExtensions.TryParseWire(fromStage, out var stage))
                return Results.BadRequest(new { error = "Invalid fromStage. Expected auto, render, layout, ocr, or embed.", code = "invalid_stage" });

            var found = await inspector.GetInspectorDocumentAsync(documentId, ct);
            if (found is null)
                return Results.NotFound();

            var doc = found.Value.Document;
            if (doc.FileSizeBytes > limits.Value.MaxFileSizeBytes)
                return Results.BadRequest(new { error = "File exceeds current size limit.", code = "file_too_large" });

            using var _ = BeginAdminTenantScope(httpContext, mutableTenant, doc.TenantId);
            try
            {
                var outcome = await ingestion.AdminReprocessAsync(doc, stage, ct);
                var job = outcome.Job!;
                return Results.Accepted($"/api/jobs/{job.Id}", new
                {
                    outcome.Document.Id,
                    outcome.Document.Version,
                    jobId = job.Id,
                    status = job.Status.ToString(),
                    startStage = stage.ToWireName()
                });
            }
            catch (DocumentVersionConflictException ex)
            {
                return Results.Conflict(new { error = ex.Message, code = "version_conflict" });
            }
            catch (InvalidDataException)
            {
                return Results.Conflict(new { error = "The stored original failed verification.", code = "version_conflict" });
            }
        }).RequireRateLimiting("rag-api");

        app.MapPatch("/api/admin/ocr-inspector/chunks/{chunkId:guid}", async (
            Guid chunkId,
            UpdateChunkRequest req,
            HttpContext httpContext,
            DocMindDbContext db,
            MutableTenantContext mutableTenant,
            DocumentIngestionService ingestion,
            CancellationToken ct) =>
        {
            var owner = await db.Chunks.IgnoreQueryFilters().AsNoTracking()
                .Include(c => c.Document)
                .Where(c => c.Id == chunkId && c.Document != null)
                .Select(c => new { c.Document!.TenantId })
                .FirstOrDefaultAsync(ct);
            if (owner is null)
                return Results.NotFound();

            using var _ = BeginAdminTenantScope(httpContext, mutableTenant, owner.TenantId);
            try
            {
                var updated = await ingestion.ReindexChunkAsync(chunkId, req.Content, req.MarkReviewed, ct);
                if (updated is null) return Results.NotFound();

                return Results.Ok(new
                {
                    updated.Id,
                    updated.DocumentId,
                    updated.ChunkIndex,
                    updated.Content,
                    updated.SectionTitle,
                    updated.PageNumber,
                    updated.TokenEstimate,
                    updated.IsOcr,
                    updated.OcrConfidence,
                    updated.NeedsReview,
                    sourceMeta = DocumentSourceMeta.Deserialize(updated.SourceMetaJson)
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapDelete("/api/admin/ocr-inspector/documents/{documentId:guid}", async (
            Guid documentId,
            HttpContext httpContext,
            IAdminOcrInspectorStore inspector,
            MutableTenantContext mutableTenant,
            IDocumentStore store,
            IDurableIngestionStore durableStore,
            IOcrPageStorage pageStorage,
            IPdfStageStore stageStore,
            CancellationToken ct) =>
        {
            var found = await inspector.GetInspectorDocumentAsync(documentId, ct);
            if (found is null)
                return Results.NotFound();

            var doc = found.Value.Document;
            using var _ = BeginAdminTenantScope(httpContext, mutableTenant, doc.TenantId);
            var removed = await store.DeleteAsync(documentId, ct);
            if (!removed) return Results.NotFound();

            await pageStorage.DeleteDocumentPagesAsync(documentId, ct);
            if (!await durableStore.HasContentHashReferenceAsync(doc.TenantId, doc.ContentHash, ct))
                await stageStore.DeleteContentStagesAsync(doc.TenantId, doc.ContentHash, ct);
            return Results.NoContent();
        });
    }

    private static IDisposable BeginAdminTenantScope(HttpContext httpContext, MutableTenantContext mutableTenant, Guid tenantId)
    {
        var hadClaims = httpContext.Items.TryGetValue(AuthItemKeys.Claims, out var originalClaims);
        var origTenantId = mutableTenant.TenantId;
        var origAccountId = mutableTenant.AccountId;
        var origRole = mutableTenant.Role;
        var origAuth = mutableTenant.IsAuthenticated;
        httpContext.Items[AuthItemKeys.Claims] = new AuthClaimPayload(null, tenantId, "Admin", "Admin", DateTimeOffset.UtcNow.AddDays(1));
        mutableTenant.Set(tenantId, null, "Admin", isAuthenticated: true);
        return new ScopeRestore(() =>
        {
            if (hadClaims) httpContext.Items[AuthItemKeys.Claims] = originalClaims;
            else httpContext.Items.Remove(AuthItemKeys.Claims);
            mutableTenant.Set(origTenantId, origAccountId, origRole, origAuth);
        });
    }

    private sealed class ScopeRestore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private static OcrPageDiagnostics SynthesizeFromChunks(
        KnowledgeDocument doc,
        IngestionJob? latestJob,
        int pageNumber,
        IReadOnlyList<DocumentChunk> pageChunks,
        string layoutModelPath,
        EffectiveOcrSettings settings)
    {
        var regions = new List<OcrInspectedRegion>(pageChunks.Count);
        var raw = new List<OcrRawDetection>(pageChunks.Count);
        for (var i = 0; i < pageChunks.Count; i++)
        {
            var chunk = pageChunks[i];
            var meta = DocumentSourceMeta.Deserialize(chunk.SourceMetaJson);
            var bbox = meta?.Bbox;
            var regionType = meta?.RegionType ?? (chunk.IsOcr ? "plain_text" : "native_text");
            regions.Add(new OcrInspectedRegion(
                i,
                i,
                regionType,
                0, 0, 0, 0,
                bbox,
                chunk.OcrConfidence ?? 1.0,
                0,
                null,
                null,
                null,
                false,
                chunk.IsOcr ? 1 : 0,
                doc.Status == DocumentStatus.Failed ? "Failed" : "Pass",
                latestJob?.ErrorMessage,
                chunk.Content,
                chunk.NeedsReview,
                null));
            raw.Add(new OcrRawDetection(i, regionType, 0, 0, 0, 0, chunk.OcrConfidence ?? 1.0, false, false, i));
        }

        var outcome = latestJob?.Status.ToString() ?? doc.Status.ToString();
        return new OcrPageDiagnostics(
            pageNumber,
            0,
            0,
            pageChunks.Select(c => DocumentSourceMeta.Deserialize(c.SourceMetaJson)?.ExtractionMethod).FirstOrDefault(m => m is not null)
                ?? (doc.ContentType.Contains("pdf", StringComparison.OrdinalIgnoreCase) ? "PdfNativeOrLegacy" : "DocumentParser"),
            Path.GetFileName(layoutModelPath),
            settings.RegionCropPaddingPx,
            settings.MaxRegionsPerBatch,
            regions.Count,
            0,
            0,
            regions.Count,
            0,
            regions.Count,
            outcome,
            latestJob?.ErrorMessage ?? doc.ErrorMessage,
            new OcrPipelineTimings(0, 0, 0, 0, 0),
            raw,
            regions,
            [],
            doc.CreatedAtUtc,
            settings.RenderScalePx);
    }
}
