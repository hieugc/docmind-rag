using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore
{
    public async Task<AdminInspectorFilterData> ListInspectorDocumentsAsync(
        Guid? tenantId,
        Guid? notebookId,
        string? status,
        CancellationToken ct = default,
        bool? needsReview = null)
    {
        var notebooks = await db.Notebooks.IgnoreQueryFilters().AsNoTracking()
            .OrderByDescending(n => n.CreatedAtUtc)
            .Select(n => new { n.Id, n.TenantId, n.Title })
            .ToListAsync(ct);

        var notebookTitles = notebooks.ToDictionary(n => n.Id, n => n.Title);

        var docsQuery = db.Documents.IgnoreQueryFilters().AsNoTracking();
        if (tenantId.HasValue) docsQuery = docsQuery.Where(d => d.TenantId == tenantId.Value);
        if (notebookId.HasValue) docsQuery = docsQuery.Where(d => d.NotebookId == notebookId.Value);
        if (needsReview == true)
        {
            docsQuery = docsQuery.Where(d =>
                d.OcrQualityStatus == OcrQualityStatus.NeedsReview
                || d.NeedsReviewPageCount > 0
                || db.Chunks.IgnoreQueryFilters().Any(c => c.DocumentId == d.Id && c.NeedsReview));
        }
        if (!string.IsNullOrWhiteSpace(status))
        {
            var trimmedStatus = status.Trim();
            var matchedDocStatus = Enum.TryParse<DocumentStatus>(trimmedStatus, true, out var ds) ? ds : (DocumentStatus?)null;
            var matchedJobStatus = Enum.TryParse<IngestionJobStatus>(trimmedStatus, true, out var js) ? js : (IngestionJobStatus?)null;
            if (matchedDocStatus is null && matchedJobStatus is null)
            {
                docsQuery = docsQuery.Where(_ => false);
            }
            else
            {
                docsQuery = docsQuery.Where(d =>
                    (matchedDocStatus.HasValue && d.Status == matchedDocStatus.Value)
                    || (matchedJobStatus.HasValue && db.IngestionJobs.IgnoreQueryFilters()
                        .Where(j => j.DocumentId == d.Id)
                        .OrderByDescending(j => j.CreatedAtUtc)
                        .Select(j => (IngestionJobStatus?)j.Status)
                        .FirstOrDefault() == matchedJobStatus.Value));
            }
        }

        var limit = settingsProvider is not null
            ? Math.Clamp((await settingsProvider.GetCurrentAsync(ct)).InspectorListLimit, 1, 1000)
            : 200;
        var orderedQuery = needsReview == true
            ? docsQuery.OrderByDescending(d => d.NeedsReviewPageCount).ThenByDescending(d => d.CreatedAtUtc)
            : docsQuery.OrderByDescending(d => d.CreatedAtUtc);
        var docs = await orderedQuery
            .Take(limit)
            .ToListAsync(ct);

        var docIds = docs.Select(d => d.Id).ToArray();
        var latestJobs = docIds.Length == 0
            ? new Dictionary<Guid, IngestionJob>()
            : (await db.IngestionJobs.IgnoreQueryFilters().AsNoTracking()
                .Where(j => docIds.Contains(j.DocumentId))
                .OrderByDescending(j => j.CreatedAtUtc)
                .ToListAsync(ct))
                .GroupBy(j => j.DocumentId)
                .ToDictionary(g => g.Key, g => g.First());

        var tenantIds = notebooks.Select(n => n.TenantId)
            .Concat(docs.Select(d => d.TenantId))
            .Distinct()
            .Order()
            .ToArray();

        var notebookOptions = notebooks
            .Where(n => !tenantId.HasValue || n.TenantId == tenantId.Value)
            .Select(n => new AdminInspectorNotebookOption(n.Id, n.TenantId, n.Title))
            .ToArray();

        var summaries = new List<AdminInspectedDocumentSummary>(docs.Count);
        foreach (var d in docs)
        {
            latestJobs.TryGetValue(d.Id, out var job);
            var effectiveStatus = job?.Status.ToString() ?? d.Status.ToString();
            if (!string.IsNullOrWhiteSpace(status)
                && !effectiveStatus.Equals(status.Trim(), StringComparison.OrdinalIgnoreCase)
                && !d.Status.ToString().Equals(status.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            summaries.Add(new AdminInspectedDocumentSummary(
                d.Id,
                d.TenantId,
                d.NotebookId,
                notebookTitles.GetValueOrDefault(d.NotebookId, "Deleted Notebook"),
                d.FileName,
                d.ContentType,
                d.FileSizeBytes,
                d.Status.ToString(),
                d.Version,
                d.IsActive,
                d.ChunkCount,
                d.CreatedAtUtc,
                job?.Id,
                job?.Status.ToString(),
                job?.Attempts ?? 0,
                job?.ProcessedPages ?? 0,
                job?.TotalPages ?? 0,
                job?.ErrorMessage ?? d.ErrorMessage,
                job?.RouteSummaryJson,
                job?.LayoutStatsJson,
                job?.CompletedAtUtc,
                job?.StartStage,
                job?.CurrentStage,
                job?.StageProgressJson,
                d.DeletedFromWorkspaceAtUtc.HasValue,
                d.DeletedFromWorkspaceAtUtc,
                d.OwnerUserId,
                d.OcrQualityStatus.ToString(),
                d.NeedsReviewPageCount,
                d.OcrPipelineMode,
                d.RowVersion));
        }

        return new AdminInspectorFilterData(tenantIds, notebookOptions, summaries);
    }

    public async Task<(KnowledgeDocument Document, Notebook Notebook, IngestionJob? LatestJob, IReadOnlyList<DocumentChunk> Chunks)?> GetInspectorDocumentAsync(
        Guid documentId,
        CancellationToken ct = default)
    {
        var doc = await db.Documents.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc is null) return null;

        var notebook = await db.Notebooks.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(n => n.Id == doc.NotebookId, ct)
            ?? new Notebook { Id = doc.NotebookId, TenantId = doc.TenantId, Title = "Deleted Notebook" };

        var latestJob = await db.IngestionJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(j => j.DocumentId == documentId)
            .OrderByDescending(j => j.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);

        var chunks = await db.Chunks.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.DocumentId == documentId)
            .OrderBy(c => c.ChunkIndex)
            .Select(c => new DocumentChunk
            {
                Id = c.Id,
                DocumentId = c.DocumentId,
                ChunkIndex = c.ChunkIndex,
                NodeId = c.NodeId,
                Content = c.Content,
                SectionTitle = c.SectionTitle,
                PageNumber = c.PageNumber,
                SourceMetaJson = c.SourceMetaJson,
                TokenEstimate = c.TokenEstimate,
                IsOcr = c.IsOcr,
                OcrConfidence = c.OcrConfidence,
                NeedsReview = c.NeedsReview,
                RowVersion = c.RowVersion
            })
            .ToListAsync(ct);

        return (doc, notebook, latestJob, chunks);
    }
}
