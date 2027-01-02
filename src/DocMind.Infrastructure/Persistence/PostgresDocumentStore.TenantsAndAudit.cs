using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore
{
    private bool CanMutateSharedOrForeign
        => tenantContext.IsAdmin || tenantContext.GetScopeMode() == AccessScopeMode.AdminRepair;

    private IQueryable<Notebook> OwnedMutableNotebooks()
    {
        var owner = tenantContext.GetOwnerUserId();
        return CanMutateSharedOrForeign
            ? db.Notebooks
            : db.Notebooks.Where(n => n.OwnerUserId == owner && n.Visibility == DocumentVisibility.PrivateOwnerOnly);
    }

    private IQueryable<KnowledgeDocument> OwnedMutableDocuments()
    {
        var owner = tenantContext.GetOwnerUserId();
        return CanMutateSharedOrForeign
            ? db.Documents
            : db.Documents.Where(d => d.OwnerUserId == owner && d.Visibility == DocumentVisibility.PrivateOwnerOnly);
    }

    public Task<Tenant?> GetTenantAsync(Guid tenantId, CancellationToken ct = default)
        => db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId, ct);

    public async Task<Tenant> EnsureTenantAsync(Guid tenantId, string? defaultName = null, CancellationToken ct = default)
    {
        var existing = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId, ct);
        if (existing is not null) return existing;

        var now = timeProvider?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        var name = string.IsNullOrWhiteSpace(defaultName) ? $"Tenant {tenantId.ToString("N")[..8]}" : defaultName.Trim();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO tenants ("Id", "Name", "LowOcrQualityAction", "RequireExplicitDocuments", "CreatedAtUtc", "UpdatedAtUtc")
            VALUES ({tenantId}, {name}, 0, false, {now}, {now})
            ON CONFLICT ("Id") DO NOTHING
            """, ct);
        return await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId, ct);
    }

    public async Task<Tenant> UpsertTenantAsync(Tenant tenant, CancellationToken ct = default)
    {
        var now = timeProvider?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        var existing = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenant.Id, ct);
        if (existing is null)
        {
            tenant.UpdatedAtUtc = now;
            db.Tenants.Add(tenant);
        }
        else
        {
            existing.Name = tenant.Name;
            existing.DefaultAgentPrompt = tenant.DefaultAgentPrompt;
            existing.LowOcrQualityAction = tenant.LowOcrQualityAction;
            existing.RequireExplicitDocuments = tenant.RequireExplicitDocuments;
            existing.MaxDailySpendUsd = tenant.MaxDailySpendUsd;
            existing.MaxOcrCallsPerDay = tenant.MaxOcrCallsPerDay;
            existing.SigningKeyRef = tenant.SigningKeyRef;
            existing.UpdatedAtUtc = now;
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenant.Id, ct);
    }

    public async Task RecordAuditEventAsync(AdminAuditEvent auditEvent, CancellationToken ct = default)
    {
        db.AdminAuditEvents.Add(auditEvent);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<AdminAuditEvent>> ListAuditEventsAsync(
        Guid? targetTenantId = null, Guid? documentId = null, int limit = 100, CancellationToken ct = default)
    {
        var query = db.AdminAuditEvents.AsNoTracking();
        if (targetTenantId.HasValue) query = query.Where(e => e.TargetTenantId == targetTenantId.Value);
        if (documentId.HasValue) query = query.Where(e => e.DocumentId == documentId.Value);
        return await query.OrderByDescending(e => e.CreatedAtUtc).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct);
    }

    public async Task RecordCorrectionAsync(OcrCorrection correction, CancellationToken ct = default)
    {
        db.OcrCorrections.Add(correction);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<OcrCorrection>> ListCorrectionsAsync(
        Guid? tenantId = null, Guid? documentId = null, int limit = 100, CancellationToken ct = default)
    {
        var query = db.OcrCorrections.IgnoreQueryFilters().AsNoTracking();
        if (tenantId.HasValue) query = query.Where(c => c.TenantId == tenantId.Value);
        if (documentId.HasValue) query = query.Where(c => c.DocumentId == documentId.Value);
        return await query.OrderByDescending(c => c.CreatedAtUtc).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct);
    }

    public async Task<OcrLearningAnalytics> GetOcrLearningAnalyticsAsync(
        Guid? tenantId = null, CancellationToken ct = default)
    {
        var docsQuery = db.Documents.IgnoreQueryFilters().AsNoTracking()
            .Where(d => d.IsActive && d.OcrPipelineMode != "native");
        if (tenantId.HasValue)
            docsQuery = docsQuery.Where(d => d.TenantId == tenantId.Value);

        var docs = await docsQuery
            .Select(d => new { d.OcrPipelineMode, d.OcrQualityStatus, d.NeedsReviewPageCount })
            .ToListAsync(ct);

        var totalDocs = docs.Count;
        var verified = docs.Count(d => d.OcrQualityStatus == OcrQualityStatus.Verified);
        var needsReview = docs.Count(d => d.OcrQualityStatus == OcrQualityStatus.NeedsReview || d.NeedsReviewPageCount > 0);
        var rejected = docs.Count(d => d.OcrQualityStatus == OcrQualityStatus.Rejected);
        var needsReviewRate = totalDocs == 0 ? 0.0 : Math.Round((double)needsReview / totalDocs, 4);

        var byMode = docs
            .GroupBy(d => string.IsNullOrWhiteSpace(d.OcrPipelineMode) ? "layout_v1" : d.OcrPipelineMode)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new OcrPipelineModeBreakdown(
                g.Key,
                g.Count(),
                g.Count(x => x.OcrQualityStatus == OcrQualityStatus.NeedsReview || x.NeedsReviewPageCount > 0)))
            .ToArray();

        var corrQuery = db.OcrCorrections.IgnoreQueryFilters().AsNoTracking();
        if (tenantId.HasValue)
            corrQuery = corrQuery.Where(c => c.TenantId == tenantId.Value);

        var corrections = await corrQuery
            .OrderByDescending(c => c.CreatedAtUtc)
            .Take(2_000)
            .Select(c => new { c.ErrorCategory, c.OcrProvider, c.OcrModel, c.OriginalText, c.CorrectedText })
            .ToListAsync(ct);

        var scored = corrections
            .Select(c => (
                Category: string.IsNullOrWhiteSpace(c.ErrorCategory) ? "uncategorized" : c.ErrorCategory.Trim(),
                Provider: string.IsNullOrWhiteSpace(c.OcrProvider) ? "unknown" : c.OcrProvider.Trim(),
                Model: string.IsNullOrWhiteSpace(c.OcrModel) ? "unknown" : c.OcrModel.Trim(),
                Cer: (!string.IsNullOrWhiteSpace(c.OriginalText) || !string.IsNullOrWhiteSpace(c.CorrectedText))
                    ? (double?)OcrCerCalculator.ComputeCer(c.CorrectedText, c.OriginalText)
                    : null))
            .ToArray();

        var cerValues = scored.Where(s => s.Cer.HasValue).Select(s => s.Cer!.Value).ToArray();
        double? avgCer = cerValues.Length == 0 ? null : Math.Round(cerValues.Average(), 4);
        var byCategory = scored
            .GroupBy(s => s.Category, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var vals = g.Where(x => x.Cer.HasValue).Select(x => x.Cer!.Value).ToArray();
                return new OcrCategoryBreakdown(g.Key, g.Count(), vals.Length == 0 ? 0.0 : Math.Round(vals.Average(), 4));
            })
            .ToArray();
        var byModel = scored
            .GroupBy(s => (s.Provider, s.Model))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key.Provider, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var vals = g.Where(x => x.Cer.HasValue).Select(x => x.Cer!.Value).ToArray();
                return new OcrModelBreakdown(g.Key.Provider, g.Key.Model, g.Count(), vals.Length == 0 ? 0.0 : Math.Round(vals.Average(), 4));
            })
            .ToArray();

        return new OcrLearningAnalytics(
            totalDocs,
            verified,
            needsReview,
            rejected,
            needsReviewRate,
            scored.Length,
            avgCer,
            byMode,
            byCategory,
            byModel);
    }

    public async Task<OcrGoldenDatasetExport> ExportGoldenDatasetAsync(
        Guid? tenantId = null, int limit = 200, bool anonymized = false, CancellationToken ct = default)
    {
        var boundedLimit = Math.Clamp(limit, 1, 1_000);
        var corrQuery = db.OcrCorrections.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.OriginalText != null && c.CorrectedText != null);
        if (tenantId.HasValue)
            corrQuery = corrQuery.Where(c => c.TenantId == tenantId.Value);

        var rows = await corrQuery
            .OrderByDescending(c => c.CreatedAtUtc)
            .Take(boundedLimit)
            .ToListAsync(ct);

        var docIds = rows.Select(r => r.DocumentId).Distinct().ToArray();
        var docMeta = docIds.Length == 0
            ? new Dictionary<Guid, (string FileName, string ContentHash, string Mode)>()
            : (await db.Documents.IgnoreQueryFilters().AsNoTracking()
                .Where(d => docIds.Contains(d.Id))
                .Select(d => new { d.Id, d.FileName, d.ContentHash, d.OcrPipelineMode })
                .ToListAsync(ct))
                .ToDictionary(d => d.Id, d => (d.FileName, d.ContentHash, Mode: d.OcrPipelineMode));

        var samples = rows.Select(r =>
        {
            var hasDoc = docMeta.TryGetValue(r.DocumentId, out var meta);
            var before = r.OriginalText ?? string.Empty;
            var expected = r.CorrectedText ?? string.Empty;
            var cer = OcrCerCalculator.ComputeCer(expected, before);
            return new OcrGoldenSample(
                CorrectionId: r.Id,
                DocumentId: anonymized ? null : r.DocumentId,
                FileName: anonymized ? null : (hasDoc ? meta.FileName : null),
                ContentHash: hasDoc ? meta.ContentHash : string.Empty,
                PageNumber: r.PageNumber ?? 1,
                OcrPipelineMode: hasDoc && !string.IsNullOrWhiteSpace(meta.Mode) ? meta.Mode : "layout_v1",
                OcrProvider: r.OcrProvider ?? "unknown",
                OcrModel: r.OcrModel ?? "unknown",
                PromptHash: r.PromptHash,
                ErrorCategory: string.IsNullOrWhiteSpace(r.ErrorCategory) ? "uncategorized" : r.ErrorCategory,
                BeforeText: before,
                ExpectedText: expected,
                CharacterErrorRate: cer,
                CreatedAtUtc: r.CreatedAtUtc);
        }).ToArray();

        double? avgCer = samples.Length == 0 ? null : Math.Round(samples.Average(s => s.CharacterErrorRate), 4);
        var now = timeProvider?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        return new OcrGoldenDatasetExport("docmind-ocr-golden-v1", now, samples.Length, avgCer, samples);
    }

    public async Task<Notebook?> UpdateNotebookAgentPromptAsync(
        Guid notebookId,
        string? agentPrompt,
        string? agentPromptHash,
        CancellationToken ct = default)
    {
        var updated = await OwnedMutableNotebooks()
            .Where(n => n.Id == notebookId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(n => n.AgentPrompt, agentPrompt)
                .SetProperty(n => n.AgentPromptHash, agentPromptHash), ct);
        return updated == 0 ? null : await GetNotebookAsync(notebookId, ct);
    }

    public async Task<KnowledgeDocument?> UpdateDocumentQualityStatusAsync(
        Guid documentId,
        OcrQualityStatus qualityStatus,
        int? needsReviewPageCount = null,
        string? qualityIssuesJson = null,
        CancellationToken ct = default)
    {
        var doc = await OwnedMutableDocuments().FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc is null) return null;

        doc.OcrQualityStatus = qualityStatus;
        if (needsReviewPageCount.HasValue) doc.NeedsReviewPageCount = Math.Max(0, needsReviewPageCount.Value);
        if (qualityIssuesJson is not null) doc.OcrQualityIssuesJson = qualityIssuesJson;
        doc.RowVersion++;
        if (qualityStatus == OcrQualityStatus.Verified)
        {
            doc.NeedsReviewPageCount = 0;
            await db.Chunks.Where(c => c.DocumentId == documentId && c.NeedsReview)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.NeedsReview, false), ct);
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return await GetMetadataAsync(documentId, ct);
    }

    public async Task<DocumentChunk?> UpdateChunkWithCorrectionAsync(
        Guid chunkId,
        string content,
        float[] embedding,
        int tokenEstimate,
        bool needsReview,
        long? expectedRowVersion,
        string? errorCategory,
        Guid? actorAccountId,
        string? ocrProvider = null,
        string? ocrModel = null,
        string? promptHash = null,
        CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var entity = await db.Chunks
            .Include(c => c.Document)
            .FirstOrDefaultAsync(c => c.Document != null && c.Document.DeletedFromWorkspaceAtUtc == null && c.Id == chunkId, ct);
        if (entity is null) return null;

        var doc = entity.Document!;
        if (!CanMutateSharedOrForeign
            && (doc.OwnerUserId != tenantContext.GetOwnerUserId() || doc.Visibility != DocumentVisibility.PrivateOwnerOnly))
        {
            return null;
        }

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT 1 FROM documents WHERE "Id" = {doc.Id} AND "TenantId" = {doc.TenantId} FOR UPDATE""", ct);

        if (expectedRowVersion.HasValue && entity.RowVersion != expectedRowVersion.Value)
            throw new ConcurrencyConflictException($"Chunk {chunkId} was modified concurrently (expected RowVersion {expectedRowVersion.Value}, actual {entity.RowVersion}).");

        var originalContent = entity.Content;
        var prevHadSheet = DocumentSourceMeta.Deserialize(entity.SourceMetaJson)?.Sheet is not null;
        entity.Content = content;
        entity.Embedding = new Vector(embedding);
        entity.TokenEstimate = tokenEstimate;
        entity.NeedsReview = needsReview;
        entity.RowVersion++;
        doc.RowVersion++;

        // Append immutable correction signal when content changed or an explicit error category was reported.
        if (!string.Equals(originalContent, content, StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(errorCategory))
        {
            db.OcrCorrections.Add(new OcrCorrection
            {
                TenantId = doc.TenantId,
                OwnerUserId = doc.OwnerUserId,
                DocumentId = doc.Id,
                ChunkId = entity.Id,
                PageNumber = entity.PageNumber,
                OriginalText = originalContent,
                CorrectedText = content,
                ErrorCategory = string.IsNullOrWhiteSpace(errorCategory) ? "manual_edit" : errorCategory.Trim(),
                OcrProvider = ocrProvider,
                OcrModel = ocrModel,
                PromptHash = promptHash,
                ActorAccountId = actorAccountId
            });

            // Invalidate stale OCR cache entries for this exact (TenantId, CacheOwnerKey, ContentHash, PageNumber) inside the transaction.
            await ((IOcrCacheStore)this).InvalidatePageAsync(doc.TenantId, doc.CacheOwnerKey, doc.ContentHash, entity.PageNumber, ct);
        }

        await InvalidateSummariesAsync(doc, [entity.NodeId], ct);

        var allChunks = await db.Chunks
            .Where(c => c.DocumentId == doc.Id)
            .OrderBy(c => c.ChunkIndex)
            .ToListAsync(ct);

        // Update page-level NeedsReviewPageCount and OcrQualityStatus based on remaining flagged OCR chunks.
        var reviewPages = allChunks
            .Where(c => c.NeedsReview && c.PageNumber.HasValue)
            .Select(c => c.PageNumber!.Value)
            .Distinct()
            .Count();
        doc.NeedsReviewPageCount = reviewPages;
        if (doc.OcrQualityStatus == OcrQualityStatus.NeedsReview && reviewPages == 0 && !allChunks.Any(c => c.NeedsReview))
            doc.OcrQualityStatus = OcrQualityStatus.Verified;

        if (!SpreadsheetProfiles.IsSpreadsheet(doc.FileName)
            && (prevHadSheet || LooksLikeTableContent(content)
                || await db.Sheets.AnyAsync(s => s.DocumentId == doc.Id, ct)))
        {
            await ResyncOcrSheetsForDocumentAsync(doc, allChunks, ct);
        }

        await ResyncEntityLinksForDocumentAsync(doc, allChunks, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new DocumentChunk
        {
            Id = entity.Id,
            DocumentId = entity.DocumentId,
            ChunkIndex = entity.ChunkIndex,
            NodeId = entity.NodeId,
            Content = entity.Content,
            SectionTitle = entity.SectionTitle,
            PageNumber = entity.PageNumber,
            SourceMetaJson = entity.SourceMetaJson,
            TokenEstimate = entity.TokenEstimate,
            IsOcr = entity.IsOcr,
            OcrConfidence = entity.OcrConfidence,
            NeedsReview = entity.NeedsReview,
            RowVersion = entity.RowVersion
        };
    }
}
