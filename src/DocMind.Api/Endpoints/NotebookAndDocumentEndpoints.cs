using DocMind.Api.Security;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using Microsoft.Extensions.Options;

namespace DocMind.Api.Endpoints;

public static class NotebookAndDocumentEndpoints
{
    public static void MapNotebookAndDocumentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/notebooks", async (IDocumentStore store, CancellationToken ct) =>
        {
            await store.EnsureDefaultNotebookAsync(ct);
            var notebooks = await store.ListNotebooksAsync(ct);
            return Results.Ok(notebooks);
        });

        app.MapPost("/api/notebooks", async (
            CreateNotebookRequest req,
            IDocumentStore store,
            IQuotaService quotaService,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Title))
                return Results.BadRequest(new { error = "Notebook title is required." });

            var quota = await quotaService.GetCurrentQuotaAsync(ct);
            int? maxNotebooks = quota is not null && !quota.IsBypass ? quota.MaxNotebooks : null;
            var notebook = new Notebook { Title = req.Title.Trim(), Description = req.Description?.Trim() };
            if (!await store.TryCreateNotebookAsync(notebook, maxNotebooks, ct))
                return Results.Json(new { error = $"Notebook limit ({maxNotebooks}) reached.", code = "notebook_limit_exceeded" }, statusCode: 429);

            return Results.Created($"/api/notebooks/{notebook.Id}", notebook);
        });

        app.MapPut("/api/notebooks/{id:guid}/agent-prompt", async (
            Guid id,
            UpdateNotebookAgentPromptRequest req,
            IDocumentStore store,
            CancellationToken ct) =>
        {
            try
            {
                var (normalized, hash) = PromptComposer.NormalizeAndHash(req.AgentPrompt);
                var updated = await store.UpdateNotebookAgentPromptAsync(id, normalized, hash, ct);
                return updated is null
                    ? Results.NotFound()
                    : Results.Ok(new { updated.Id, updated.AgentPrompt, updated.AgentPromptHash });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message, code = "invalid_agent_prompt" });
            }
        }).RequireRateLimiting("rag-api");

        app.MapDelete("/api/notebooks/{id:guid}", async (Guid id, IDocumentStore store,
            IDurableIngestionStore durableStore, IOcrPageStorage pageStorage, IPdfStageStore stageStore,
            IObjectStorage objectStorage, StudioAudioCache audioCache,
            ITenantContext tenantContext, bool preserveLogs = false, CancellationToken ct = default) =>
        {
            if (preserveLogs || !tenantContext.IsAdmin)
            {
                var dismissed = await store.DismissNotebookFromWorkspaceAsync(id, ct);
                if (dismissed)
                    audioCache.EvictNotebook(tenantContext.TenantId, id);
                return dismissed ? Results.NoContent() : Results.NotFound();
            }

            var docs = await store.ListAsync(id, ct);
            var deleted = await store.DeleteNotebookAsync(id, ct);
            if (!deleted) return Results.NotFound();

            audioCache.EvictNotebook(tenantContext.TenantId, id);
            await objectStorage.DeletePrefixAsync(DocumentObjectKeys.NotebookAudioPrefix(tenantContext.TenantId, id), ct);

            foreach (var doc in docs)
                await pageStorage.DeleteDocumentPagesAsync(doc.Id, ct);

            foreach (var pair in docs.Select(d => (d.TenantId, d.ContentHash, d.CacheOwnerKey)).Distinct())
            {
                if (!await durableStore.HasContentHashReferenceAsync(pair.TenantId, pair.ContentHash, ct, pair.CacheOwnerKey))
                    await stageStore.DeleteContentStagesAsync(pair.TenantId, pair.ContentHash, ct, pair.CacheOwnerKey);
            }

            return Results.NoContent();
        });

        app.MapGet("/api/documents", async (Guid? notebookId, IDocumentStore store, ITenantPolicyStore? tenantPolicy, ITenantContext tenantCtx, CancellationToken ct) =>
        {
            var docs = await store.ListAsync(notebookId, ct);
            var jobs = await store.GetLatestJobsByDocumentIdsAsync(docs.Select(d => d.Id).ToArray(), ct);
            var tenant = tenantPolicy is not null ? await tenantPolicy.GetTenantAsync(tenantCtx.TenantId, ct) : null;
            var lowQualityAction = tenant?.LowOcrQualityAction ?? LowOcrQualityAction.ServeWithWarning;
            return Results.Ok(docs.Select(d =>
            {
                jobs.TryGetValue(d.Id, out var job);
                return new
                {
                    d.Id,
                    d.NotebookId,
                    d.OwnerUserId,
                    visibility = d.Visibility.ToString(),
                    d.FileName,
                    d.ContentType,
                    d.FileSizeBytes,
                    status = d.Status.ToString(),
                    lifecycleStatus = AccessOwnership.ComputeWireLifecycleStatus(d.Status, job?.Status, d.OcrQualityStatus, lowQualityAction),
                    ocrQualityStatus = d.OcrQualityStatus.ToString(),
                    d.OcrPipelineMode,
                    d.NeedsReviewPageCount,
                    d.RowVersion,
                    d.IsSelected,
                    d.IsActive,
                    d.Version,
                    d.LogicalDocKey,
                    d.ReplacesDocumentId,
                    d.ChunkCount,
                    d.OriginalPageCount,
                    d.IndexedPageCount,
                    errorMessage = d.ErrorMessage ?? job?.ErrorMessage,
                    d.CreatedAtUtc,
                    jobId = job?.Id,
                    jobStatus = job?.Status.ToString(),
                    processedPages = job?.ProcessedPages,
                    totalPages = job?.TotalPages,
                    startStage = job?.StartStage,
                    currentStage = job?.CurrentStage,
                    stages = PdfStageProgressTracker.Parse(job?.StageProgressJson)
                };
            }));
        });

        app.MapPost("/api/documents", async (
            IFormFile file,
            Guid? notebookId,
            Guid? replacesDocumentId,
            DocumentIngestionService ingestion,
            IQuotaService quotaService,
            ISystemSettingsProvider settingsProvider,
            IOptions<IngestionOptions> ingestionOpts,
            PdfEngineReadiness engine,
            CancellationToken ct) =>
        {
            if (file.Length == 0)
                return Results.BadRequest(new { error = "Uploaded file is empty." });

            var quota = await quotaService.GetCurrentQuotaAsync(ct);
            var effectiveMaxDocs = quota is { IsBypass: false } && quota.Role.Equals("Admin", StringComparison.OrdinalIgnoreCase)
                ? int.MaxValue
                : quota?.MaxDocuments ?? (await settingsProvider.GetCurrentAsync(ct)).DefaultMaxDocumentsPerAccount;
            var maxBytes = Math.Min(ingestionOpts.Value.MaxFileSizeBytes,
                quota is not null && !quota.IsBypass ? quota.MaxFileSizeBytes : long.MaxValue);
            if (file.Length > maxBytes)
                return Results.BadRequest(new { error = $"File exceeds max size limit ({maxBytes / (1024 * 1024)} MB).", code = "file_too_large" });

            var (validSig, sigError) = await UploadValidator.ValidateAsync(file, ct);
            if (!validSig)
                return Results.BadRequest(new { error = sigError, code = "invalid_file_signature" });

            var ext = Path.GetExtension(file.FileName);
            var isPdf = ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                || file.ContentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);
            var isOcrImage = ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);
            if (isPdf && await engine.GetUnavailableReasonAsync(ct) is { } reason)
                return Results.Json(new { code = "OCR_ENGINE_UNAVAILABLE", error =
                    "Vision OCR Engine chưa sẵn sàng — vui lòng cấu hình AI Provider và Layout Model trước khi tải PDF.", reason }, statusCode: 503);

            if ((isPdf || isOcrImage) && quota is { IsBypass: false, MaxTotalOcrPages: int totalCap } && quota.TotalOcrPagesUsed >= totalCap)
            {
                return Results.Json(new
                {
                    error = $"Account OCR total page limit ({totalCap} pages) reached.",
                    code = "account_ocr_limit_exceeded"
                }, statusCode: 429);
            }

            var check = await quotaService.TryConsumeRequestAsync(ct);
            if (!check.Allowed)
                return EndpointHelpers.MapQuotaFailure(check);

            await using var stream = file.OpenReadStream();
            QueuedIngestionOutcome outcome;
            try
            {
                outcome = await ingestion.EnqueueAsync(
                    stream, file.FileName, file.ContentType ?? "application/octet-stream", file.Length,
                    ingestionOpts.Value.StagingPath, notebookId, ct, replacesDocumentId,
                    effectiveMaxDocs);
            }
            catch (LogicalDocumentQuotaException ex)
            {
                return Results.Json(new { error = ex.Message, code = "document_limit_exceeded" }, statusCode: 429);
            }
            catch (DocumentVersionConflictException ex)
            {
                return Results.Conflict(new { error = ex.Message, code = "version_conflict" });
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { error = ex.Message, code = "invalid_upload_data" });
            }

            var d = outcome.Document;
            if (outcome.Deduplicated && outcome.Job?.Status == IngestionJobStatus.Uploading)
                return Results.Conflict(new { error = "The matching upload is still being persisted.", code = "upload_pending" });

            if (outcome.Deduplicated && d.Status == DocumentStatus.Indexed)
            {
                return Results.Ok(new
                {
                    d.Id,
                    d.NotebookId,
                    d.FileName,
                    d.IsSelected, d.Version, d.IsActive, d.LogicalDocKey, d.ReplacesDocumentId,
                    d.ChunkCount,
                    d.OriginalPageCount,
                    d.IndexedPageCount,
                    status = d.Status.ToString(),
                    deduplicated = true,
                    jobId = (Guid?)null
                });
            }

            return Results.Accepted($"/api/jobs/{outcome.Job!.Id}", new
            {
                d.Id,
                d.NotebookId,
                d.FileName,
                d.IsSelected, d.Version, d.IsActive, d.LogicalDocKey, d.ReplacesDocumentId,
                d.ChunkCount,
                d.OriginalPageCount,
                d.IndexedPageCount,
                status = outcome.Job.Status.ToString(),
                deduplicated = outcome.Deduplicated,
                jobId = outcome.Job.Id
            });
        }).DisableAntiforgery().RequireRateLimiting("rag-api");

        app.MapPost("/api/documents/{id:guid}/reprocess", async (Guid id, string? fromStage, IDocumentStore store,
            DocumentIngestionService ingestion, IQuotaService quotaService, IOptions<IngestionOptions> limits, CancellationToken ct) =>
        {
            if (!IngestionStageExtensions.TryParseWire(fromStage, out var stage))
                return Results.BadRequest(new { error = "Invalid fromStage. Expected auto, render, layout, ocr, or embed.", code = "invalid_stage" });
            var source = await store.GetMetadataAsync(id, ct);
            if (source is null || await store.GetNotebookAsync(source.NotebookId, ct) is null) return Results.NotFound();
            var quota = await quotaService.GetCurrentQuotaAsync(ct);
            if (source.FileSizeBytes > Math.Min(limits.Value.MaxFileSizeBytes, quota is { IsBypass: false } ? quota.MaxFileSizeBytes : long.MaxValue))
                return Results.BadRequest(new { error = "File exceeds current size limit.", code = "file_too_large" });
            var check = await quotaService.TryConsumeRequestAsync(ct);
            if (!check.Allowed) return EndpointHelpers.MapQuotaFailure(check);
            try
            {
                var outcome = await ingestion.ReprocessAsync(source, stage, ct);
                var job = outcome.Job!;
                return Results.Accepted($"/api/jobs/{job.Id}", new
                {
                    outcome.Document.Id, outcome.Document.Version, jobId = job.Id, status = job.Status.ToString(),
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

        app.MapGet("/api/jobs/{id:guid}", async (Guid id, IDocumentStore store, CancellationToken ct) =>
        {
            var job = await store.GetJobAsync(id, ct);
            if (job is null) return Results.NotFound();
            var progress = job.RouteSummaryJson is { } json ? System.Text.Json.JsonSerializer.Deserialize<PdfRouteSummary>(json) : null;
            var layoutStats = job.LayoutStatsJson is { } statsJson ? System.Text.Json.JsonSerializer.Deserialize<PdfLayoutStats>(statsJson) : null;

            return Results.Ok(new
            {
                job.Id,
                job.DocumentId,
                job.NotebookId,
                job.FileName,
                status = job.Status.ToString(),
                job.Attempts,
                job.ProcessedPages,
                job.TotalPages,
                startStage = job.StartStage ?? "auto",
                currentStage = job.CurrentStage,
                stages = PdfStageProgressTracker.Parse(job.StageProgressJson),
                routes = progress?.Routes,
                reviewPages = progress?.ReviewPages,
                layoutStats,
                job.ErrorMessage,
                job.CreatedAtUtc,
                job.CompletedAtUtc
            });
        });

        app.MapPatch("/api/documents/{id:guid}/toggle", async (
            Guid id,
            bool isSelected,
            IDocumentStore store,
            CancellationToken ct) =>
        {
            var updated = await store.SetSelectedAsync(id, isSelected, ct);
            return updated ? Results.Ok(new { id, isSelected }) : Results.NotFound();
        });

        app.MapDelete("/api/documents/{id:guid}", async (Guid id, IDocumentStore store,
            IDurableIngestionStore durableStore, IOcrPageStorage pageStorage, IPdfStageStore stageStore,
            ITenantContext tenantContext, bool preserveLogs = false, CancellationToken ct = default) =>
        {
            var existing = await store.GetMetadataAsync(id, ct);
            if (preserveLogs || !tenantContext.IsAdmin)
            {
                if (!await store.DismissFromWorkspaceAsync(id, ct))
                    return Results.NotFound();
            }
            else
            {
                if (!await store.DeleteAsync(id, ct))
                    return Results.NotFound();
                await pageStorage.DeleteDocumentPagesAsync(id, ct);
            }

            if (existing is not null && !await durableStore.HasContentHashReferenceAsync(existing.TenantId, existing.ContentHash, ct, existing.CacheOwnerKey))
                await stageStore.DeleteContentStagesAsync(existing.TenantId, existing.ContentHash, ct, existing.CacheOwnerKey);
            return Results.NoContent();
        });

        app.MapGet("/api/documents/{documentId:guid}/chunks", async (
            Guid documentId,
            IDocumentStore store,
            CancellationToken ct) =>
        {
            var chunks = await store.ListChunksByDocumentAsync(documentId, ct);
            return Results.Ok(chunks.Select(c => new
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
            }));
        });

        app.MapPatch("/api/chunks/{chunkId:guid}", async (
            Guid chunkId,
            UpdateChunkRequest req,
            DocumentIngestionService ingestion,
            IQuotaService quotaService,
            CancellationToken ct) =>
        {
            var check = await quotaService.TryConsumeRequestAsync(ct);
            if (!check.Allowed) return EndpointHelpers.MapQuotaFailure(check);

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
                    updated.NeedsReview
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapGet("/api/documents/{documentId:guid}/ocr-pages", async (
            Guid documentId,
            IDocumentStore store,
            IOcrPageStorage pageStorage,
            CancellationToken ct) =>
        {
            var doc = await store.GetMetadataAsync(documentId, ct);
            if (doc is null) return Results.NotFound();

            var pages = await pageStorage.ListStoredPageNumbersAsync(documentId, ct);
            return Results.Ok(new { documentId, pages });
        });

        app.MapPost("/api/documents/{documentId:guid}/pages/{pageNumber:int}/re-ocr", async (
            Guid documentId,
            int pageNumber,
            DocumentIngestionService ingestion,
            IQuotaService quotaService,
            CancellationToken ct) =>
        {
            if (pageNumber < 1)
                return Results.BadRequest(new { error = "Page number must be >= 1." });

            var check = await quotaService.TryConsumeRequestAsync(ct);
            if (!check.Allowed) return EndpointHelpers.MapQuotaFailure(check);

            try
            {
                var result = await ingestion.ReOcrPageAsync(documentId, pageNumber, ct);
                if (result is null)
                    return Results.NotFound(new { error = $"No stored OCR images found for document {documentId} page {pageNumber}." });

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
    }
}
