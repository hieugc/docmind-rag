using System.Linq.Expressions;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore(
    DocMindDbContext db,
    ITenantContext tenantContext,
    ISystemSettingsProvider? settingsProvider = null) : IDocumentStore, IOcrCacheStore, IPageChunkStore, IOcrUsageStore, IAccountUsageStore, IDocumentTreeStore, IStructuredTableStore, IAdminOcrInspectorStore
{
    public async Task<bool> TryReservePageAsync(DateOnly utcDay, int pageLimit, CancellationToken ct = default)
    {
        if (pageLimit <= 0) return false;
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ocr_daily_usage ("TenantId", "UtcDay", "PagesUsed", "OcrCallsUsed")
            VALUES ({tenantContext.TenantId}, {utcDay}, 1, 0)
            ON CONFLICT ("TenantId", "UtcDay") DO UPDATE
                SET "PagesUsed" = ocr_daily_usage."PagesUsed" + 1
                WHERE ocr_daily_usage."PagesUsed" < {pageLimit}
            """, ct) == 1;
    }

    public async Task<bool> TryReservePhysicalPageAsync(DateOnly utcDay, int pageLimit, int? accountTotalPageLimit, CancellationToken ct = default)
    {
        if (pageLimit <= 0) return false;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await TryReservePageAsync(utcDay, pageLimit, ct))
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        var acctOrNull = OcrIngestionScope.CurrentAccountId ?? tenantContext.AccountId;
        if (acctOrNull is Guid accountId)
        {
            if (accountTotalPageLimit is int totalCap)
            {
                if (totalCap <= 0)
                {
                    await tx.RollbackAsync(ct);
                    throw new AccountTotalOcrQuotaException(totalCap);
                }
                var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE provisioned_accounts
                    SET "TotalOcrPagesUsed" = "TotalOcrPagesUsed" + 1
                    WHERE "Id" = {accountId} AND "TotalOcrPagesUsed" < {totalCap}
                    """, ct);
                if (rows != 1)
                {
                    await tx.RollbackAsync(ct);
                    throw new AccountTotalOcrQuotaException(totalCap);
                }
            }
            else
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE provisioned_accounts
                    SET "TotalOcrPagesUsed" = "TotalOcrPagesUsed" + 1
                    WHERE "Id" = {accountId}
                    """, ct);
            }
        }

        var scopeId = acctOrNull ?? tenantContext.TenantId;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO account_daily_usage (
                "ScopeId", "AccountId", "TenantId", "UtcDay",
                "OcrPagesReserved", "OcrApiCalls", "OcrInputTokens", "OcrOutputTokens",
                "ChatCalls", "ChatInputTokens", "ChatOutputTokens",
                "EmbeddingCalls", "EmbeddingTokens")
            VALUES (
                {scopeId}, {acctOrNull}, {tenantContext.TenantId}, {utcDay},
                1, 0, 0, 0,
                0, 0, 0,
                0, 0)
            ON CONFLICT ("ScopeId", "UtcDay") DO UPDATE
                SET "OcrPagesReserved" = account_daily_usage."OcrPagesReserved" + 1
            """, ct);

        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> TryReserveOcrApiCallAsync(DateOnly utcDay, int dailyCallLimit, CancellationToken ct = default)
    {
        if (dailyCallLimit <= 0) return false;
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ocr_daily_usage ("TenantId", "UtcDay", "PagesUsed", "OcrCallsUsed")
            VALUES ({tenantContext.TenantId}, {utcDay}, 0, 1)
            ON CONFLICT ("TenantId", "UtcDay") DO UPDATE
                SET "OcrCallsUsed" = ocr_daily_usage."OcrCallsUsed" + 1
                WHERE ocr_daily_usage."OcrCallsUsed" < {dailyCallLimit}
            """, ct) == 1;
    }

    public async Task RecordUsageAsync(
        Guid tenantId,
        Guid? accountId,
        DateOnly utcDay,
        AiUsageCategory category,
        long inputTokens,
        long outputTokens,
        CancellationToken ct = default)
    {
        var scopeId = accountId ?? tenantId;
        var inTok = Math.Max(0L, inputTokens);
        var outTok = Math.Max(0L, outputTokens);
        var ocrCalls = category == AiUsageCategory.Ocr ? 1 : 0;
        var ocrIn = category == AiUsageCategory.Ocr ? inTok : 0L;
        var ocrOut = category == AiUsageCategory.Ocr ? outTok : 0L;
        var chatCalls = category == AiUsageCategory.Chat ? 1 : 0;
        var chatIn = category == AiUsageCategory.Chat ? inTok : 0L;
        var chatOut = category == AiUsageCategory.Chat ? outTok : 0L;
        var embCalls = category == AiUsageCategory.Embedding ? 1 : 0;
        var embTok = category == AiUsageCategory.Embedding ? inTok : 0L;

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO account_daily_usage (
                "ScopeId", "AccountId", "TenantId", "UtcDay",
                "OcrPagesReserved", "OcrApiCalls", "OcrInputTokens", "OcrOutputTokens",
                "ChatCalls", "ChatInputTokens", "ChatOutputTokens",
                "EmbeddingCalls", "EmbeddingTokens")
            VALUES (
                {scopeId}, {accountId}, {tenantId}, {utcDay},
                0, {ocrCalls}, {ocrIn}, {ocrOut},
                {chatCalls}, {chatIn}, {chatOut},
                {embCalls}, {embTok})
            ON CONFLICT ("ScopeId", "UtcDay") DO UPDATE
                SET "OcrApiCalls" = account_daily_usage."OcrApiCalls" + {ocrCalls},
                    "OcrInputTokens" = account_daily_usage."OcrInputTokens" + {ocrIn},
                    "OcrOutputTokens" = account_daily_usage."OcrOutputTokens" + {ocrOut},
                    "ChatCalls" = account_daily_usage."ChatCalls" + {chatCalls},
                    "ChatInputTokens" = account_daily_usage."ChatInputTokens" + {chatIn},
                    "ChatOutputTokens" = account_daily_usage."ChatOutputTokens" + {chatOut},
                    "EmbeddingCalls" = account_daily_usage."EmbeddingCalls" + {embCalls},
                    "EmbeddingTokens" = account_daily_usage."EmbeddingTokens" + {embTok}
            """, ct);
    }

    public async Task<IReadOnlyDictionary<Guid, AccountUsageSummary>> GetAccountSummariesAsync(DateOnly utcDay, CancellationToken ct = default)
    {
        var rows = await db.Set<AccountDailyUsage>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(u => u.AccountId != null)
            .GroupBy(u => u.AccountId!.Value)
            .Select(g => new
            {
                AccountId = g.Key,
                OcrPagesToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.OcrPagesReserved),
                OcrApiCallsToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.OcrApiCalls),
                OcrInputTokensToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.OcrInputTokens),
                OcrOutputTokensToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.OcrOutputTokens),
                ChatCallsToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.ChatCalls),
                ChatInputTokensToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.ChatInputTokens),
                ChatOutputTokensToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.ChatOutputTokens),
                EmbeddingCallsToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.EmbeddingCalls),
                EmbeddingTokensToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.EmbeddingTokens),
                TotalOcrApiCalls = g.Sum(x => x.OcrApiCalls),
                TotalOcrInputTokens = g.Sum(x => x.OcrInputTokens),
                TotalOcrOutputTokens = g.Sum(x => x.OcrOutputTokens),
                TotalChatCalls = g.Sum(x => x.ChatCalls),
                TotalChatInputTokens = g.Sum(x => x.ChatInputTokens),
                TotalChatOutputTokens = g.Sum(x => x.ChatOutputTokens),
                TotalEmbeddingTokens = g.Sum(x => x.EmbeddingTokens)
            })
            .ToListAsync(ct);

        return rows.ToDictionary(
            r => r.AccountId,
            r => new AccountUsageSummary(
                r.OcrPagesToday,
                r.OcrApiCallsToday,
                r.OcrInputTokensToday,
                r.OcrOutputTokensToday,
                r.ChatCallsToday,
                r.ChatInputTokensToday,
                r.ChatOutputTokensToday,
                r.EmbeddingCallsToday,
                r.EmbeddingTokensToday,
                r.TotalOcrApiCalls,
                r.TotalOcrInputTokens,
                r.TotalOcrOutputTokens,
                r.TotalChatCalls,
                r.TotalChatInputTokens,
                r.TotalChatOutputTokens,
                r.TotalEmbeddingTokens));
    }
    public async Task<Notebook> EnsureDefaultNotebookAsync(CancellationToken ct = default)
    {
        var existing = await db.Notebooks.OrderBy(n => n.CreatedAtUtc).FirstOrDefaultAsync(ct);
        if (existing is not null) return existing;

        var notebook = new Notebook
        {
            TenantId = tenantContext.TenantId,
            Title = "General Knowledge Base",
            Description = "Default enterprise notebook"
        };
        db.Notebooks.Add(notebook);
        await db.SaveChangesAsync(ct);
        return notebook;
    }

    public async Task<IReadOnlyList<Notebook>> ListNotebooksAsync(CancellationToken ct = default)
        => await db.Notebooks.AsNoTracking().OrderByDescending(n => n.CreatedAtUtc).ToListAsync(ct);

    public Task<Notebook?> GetNotebookAsync(Guid id, CancellationToken ct = default)
        => db.Notebooks.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id, ct);

    public async Task SaveNotebookAsync(Notebook notebook, CancellationToken ct = default)
    {
        notebook.TenantId = tenantContext.TenantId;
        db.Notebooks.Add(notebook);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteNotebookAsync(Guid id, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Notebooks.AnyAsync(notebook => notebook.Id == id, ct)) return false;
        await LockNotebookAsync(id, ct);
        var docs = await db.Documents.Where(doc => doc.NotebookId == id).Select(doc => doc.Id).ToArrayAsync(ct);
        foreach (var documentId in docs)
            await AddObjectDeletionAsync(documentId, ct);
        await db.IngestionJobs.Where(job => job.NotebookId == id).ExecuteDeleteAsync(ct);
        var deleted = await db.Notebooks.Where(notebook => notebook.Id == id).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        return deleted > 0;
    }

    public Task<KnowledgeDocument?> FindByHashAsync(string contentHash, Guid notebookId, CancellationToken ct = default)
        => db.Documents.AsNoTracking().FirstOrDefaultAsync(
            d => d.NotebookId == notebookId && d.ContentHash == contentHash && d.DeletedFromWorkspaceAtUtc == null, ct);

    public async Task<KnowledgeDocument?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var document = await db.Documents.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == id && d.DeletedFromWorkspaceAtUtc == null, ct);
        if (document is null) return null;

        var nodes = await db.Nodes.AsNoTracking()
            .Where(node => node.DocumentId == id)
            .OrderBy(node => node.OrderIndex)
            .ToListAsync(ct);
        document.Nodes.AddRange(nodes.Select(node => node.ToDomain()));
        document.Chunks.AddRange(await LoadTreeChunksAsync(
            db.Chunks.Where(chunk => chunk.DocumentId == id), ct));
        return document;
    }

    public async Task<IReadOnlyList<KnowledgeDocument>> ListAsync(Guid? notebookId = null, CancellationToken ct = default)
    {
        var query = db.Documents.AsNoTracking().Where(d => d.DeletedFromWorkspaceAtUtc == null);
        if (notebookId.HasValue) query = query.Where(d => d.NotebookId == notebookId.Value);
        return await query.OrderByDescending(d => d.CreatedAtUtc).ToListAsync(ct);
    }

    public Task<int> CountLogicalDocumentsAsync(CancellationToken ct = default)
        => db.Documents.AsNoTracking()
            .Where(d => d.DeletedFromWorkspaceAtUtc == null)
            .Select(d => new { d.NotebookId, d.LogicalDocKey })
            .Distinct()
            .CountAsync(ct);

    public async Task SaveAsync(KnowledgeDocument document, CancellationToken ct = default)
    {
        if (document.TenantId == Guid.Empty)
            document.TenantId = tenantContext.TenantId;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (string.IsNullOrEmpty(document.LogicalDocKey))
            document.LogicalDocKey = DocumentVersionKey.FromFileName(document.FileName);
        await SaveDocumentCoreAsync(document, ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    private async Task SaveDocumentCoreAsync(KnowledgeDocument document, CancellationToken ct)
    {
        var existing = await db.Documents.FirstOrDefaultAsync(d => d.Id == document.Id, ct);
        if (existing is null)
        {
            db.Documents.Add(document);
        }
        else
        {
            existing.Status = document.Status;
            existing.ChunkCount = document.ChunkCount;
            existing.OriginalPageCount = document.OriginalPageCount ?? existing.OriginalPageCount;
            existing.IndexedPageCount = document.IndexedPageCount ?? existing.IndexedPageCount;
            existing.ErrorMessage = document.ErrorMessage;
            existing.IsSelected = document.IsSelected;
            existing.TreeRevision = document.TreeRevision;
            existing.SummaryPending = document.SummaryPending;
            existing.IsActive = document.IsActive;
            existing.OriginalObjectKey = document.OriginalObjectKey ?? existing.OriginalObjectKey;
            existing.AssetAttemptId = document.AssetAttemptId ?? existing.AssetAttemptId;
            await db.Chunks.Where(c => c.DocumentId == document.Id).ExecuteDeleteAsync(ct);
            await db.Nodes.Where(node => node.DocumentId == document.Id).ExecuteDeleteAsync(ct);
            await db.Sheets.Where(sheet => sheet.DocumentId == document.Id).ExecuteDeleteAsync(ct);
        }

        db.Nodes.AddRange(document.Nodes.Select(DocumentNodeEntity.FromDomain));
        db.Sheets.AddRange(document.Sheets);

        foreach (var chunk in document.Chunks)
        {
            db.Chunks.Add(new DocumentChunkEntity
            {
                Id = chunk.Id,
                DocumentId = document.Id,
                ChunkIndex = chunk.ChunkIndex,
                NodeId = chunk.NodeId,
                Content = chunk.Content,
                SectionTitle = chunk.SectionTitle,
                PageNumber = chunk.PageNumber,
                SourceMetaJson = chunk.SourceMetaJson,
                TokenEstimate = chunk.TokenEstimate,
                IsOcr = chunk.IsOcr,
                OcrConfidence = chunk.OcrConfidence,
                NeedsReview = chunk.NeedsReview,
                Embedding = chunk.Embedding is null ? null : new Vector(chunk.Embedding)
            });
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateDocumentStatusAsync(Guid documentId, DocumentStatus status, int chunkCount, string? errorMessage = null, CancellationToken ct = default)
    {
        await db.Documents.Where(d => d.Id == documentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.ChunkCount, chunkCount)
                .SetProperty(d => d.ErrorMessage, errorMessage), ct);
    }

    public async Task<bool> SetSelectedAsync(Guid id, bool isSelected, CancellationToken ct = default)
        => await db.Documents.Where(d => d.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsSelected, isSelected), ct) > 0;

    public async Task<bool> DismissFromWorkspaceAsync(Guid id, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var doc = await db.Documents.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == id && item.DeletedFromWorkspaceAtUtc == null, ct);
        if (doc is null) return false;

        await LockNotebookAsync(doc.NotebookId, ct);
        var now = DateTimeOffset.UtcNow;
        var dismissed = await db.Documents
            .Where(item => item.Id == id && item.DeletedFromWorkspaceAtUtc == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.DeletedFromWorkspaceAtUtc, now)
                .SetProperty(d => d.IsActive, false)
                .SetProperty(d => d.IsSelected, false)
                .SetProperty(d => d.SummaryPending, false), ct);
        if (dismissed == 0)
        {
            await transaction.RollbackAsync(ct);
            return false;
        }

        // Preserve job rows and diagnostics for Admin OCR Inspector while cancelling active background work.
        await db.IngestionJobs
            .Where(job => job.DocumentId == id && (job.Status == IngestionJobStatus.Queued
                || job.Status == IngestionJobStatus.Uploading || job.Status == IngestionJobStatus.Processing))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, IngestionJobStatus.Failed)
                .SetProperty(j => j.ErrorMessage, "Removed from workspace by user.")
                .SetProperty(j => j.CompletedAtUtc, now)
                .SetProperty(j => j.LeaseId, (Guid?)null)
                .SetProperty(j => j.LockedUntilUtc, (DateTimeOffset?)null), ct);

        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var doc = await db.Documents.AsNoTracking().FirstOrDefaultAsync(item => item.Id == id, ct);
        if (doc is null) return false;
        await LockNotebookAsync(doc.NotebookId, ct);
        await db.IngestionJobs.Where(job => job.DocumentId == id).ExecuteDeleteAsync(ct);
        var deleted = await db.Documents.Where(item => item.Id == id).ExecuteDeleteAsync(ct);
        if (deleted > 0) await AddObjectDeletionAsync(id, ct);
        await transaction.CommitAsync(ct);
        return deleted > 0;
    }

    public async Task<IReadOnlyList<DocumentChunk>> GetChunksByNotebookAsync(
        Guid notebookId,
        IReadOnlyList<Guid>? documentIds = null,
        int limit = 24,
        CancellationToken ct = default,
        IReadOnlyList<Guid>? selectedNodeIds = null)
    {
        var query = ScopedChunks(new RetrievalScope(notebookId, null, documentIds, selectedNodeIds));

        return await query
            .OrderBy(c => c.DocumentId)
            .ThenBy(c => c.ChunkIndex)
            .Take(limit)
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
                NeedsReview = c.NeedsReview
            })
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DocumentChunk>> ListChunksByDocumentAsync(Guid documentId, CancellationToken ct = default)
        => await db.Chunks
            .AsNoTracking()
            .Include(c => c.Document)
            .Where(c => c.Document != null && c.Document.DeletedFromWorkspaceAtUtc == null && c.DocumentId == documentId)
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
                NeedsReview = c.NeedsReview
            })
            .ToListAsync(ct);

    public async Task<EmbeddingContext?> GetEmbeddingContextAsync(Guid chunkId, CancellationToken ct = default)
    {
        var row = await db.Chunks.AsNoTracking()
            .Where(c => c.Id == chunkId && c.Document != null && c.Document.DeletedFromWorkspaceAtUtc == null)
            .Select(c => new
            {
                c.Document!.FileName,
                c.PageNumber,
                c.SectionTitle,
                RootMetaJson = db.Nodes
                    .Where(n => n.DocumentId == c.DocumentId && n.NodeType == DocumentNodeType.Document)
                    .Select(n => n.SourceMetaJson)
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync(ct);
        if (row is null) return null;
        var rootMeta = DocumentSourceMeta.Deserialize(row.RootMetaJson);
        return new EmbeddingContext(row.FileName, row.PageNumber, row.SectionTitle, rootMeta?.Category, rootMeta?.Tags);
    }

    public async Task<DocumentChunk?> UpdateChunkAsync(
        Guid chunkId,
        string content,
        float[] embedding,
        int tokenEstimate,
        bool needsReview,
        CancellationToken ct = default)
    {
        var entity = await db.Chunks
            .Include(c => c.Document)
            .FirstOrDefaultAsync(c => c.Document != null && c.Document.DeletedFromWorkspaceAtUtc == null && c.Id == chunkId, ct);
        if (entity is null) return null;

        entity.Content = content;
        entity.Embedding = new Vector(embedding);
        entity.TokenEstimate = tokenEstimate;
        entity.NeedsReview = needsReview;
        await InvalidateSummariesAsync(entity.Document!, [entity.NodeId], ct);
        await db.SaveChangesAsync(ct);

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
            NeedsReview = entity.NeedsReview
        };
    }

    public async Task<IReadOnlyList<DocumentChunk>?> ReplacePageChunksAsync(
        Guid documentId,
        int pageNumber,
        IReadOnlyList<DocumentChunk> newPageChunks,
        CancellationToken ct = default,
        IReadOnlyList<DocumentNode>? proposedNodes = null)
    {
        var doc = await db.Documents.FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc is null) return null;

        var existingNodes = await db.Nodes.AsNoTracking().Where(node => node.DocumentId == documentId).ToListAsync(ct);
        var existingIds = existingNodes.Select(node => node.Id).ToHashSet();
        if (existingIds.Count > 0 && proposedNodes is not null)
        {
            var nextOrder = existingNodes.Max(node => node.OrderIndex) + 1;
            db.Nodes.AddRange(proposedNodes.Where(node => existingIds.Add(node.Id))
                .Select(node => DocumentNodeEntity.FromDomain(node with { OrderIndex = nextOrder++ })));
        }

        var existingChunks = await db.Chunks
            .Where(c => c.DocumentId == documentId)
            .OrderBy(c => c.ChunkIndex)
            .ToListAsync(ct);

        var toRemove = existingChunks.Where(c => c.PageNumber == pageNumber && c.IsOcr).ToList();
        var insertAt = toRemove.Count > 0
            ? existingChunks.IndexOf(toRemove[0])
            : existingChunks.Count(c => (c.PageNumber ?? int.MaxValue) <= pageNumber);

        foreach (var oldChunk in toRemove)
            db.Chunks.Remove(oldChunk);

        var remaining = existingChunks.Where(c => c.PageNumber != pageNumber || !c.IsOcr).ToList();
        var newEntities = newPageChunks.Select(c => new DocumentChunkEntity
        {
            Id = c.Id,
            DocumentId = documentId,
            ChunkIndex = c.ChunkIndex,
            NodeId = c.NodeId is Guid id && existingIds.Contains(id) ? id : null,
            Content = c.Content,
            SectionTitle = c.SectionTitle,
            PageNumber = pageNumber,
            SourceMetaJson = c.SourceMetaJson,
            TokenEstimate = c.TokenEstimate,
            IsOcr = c.IsOcr,
            OcrConfidence = c.OcrConfidence,
            NeedsReview = c.NeedsReview,
            Embedding = c.Embedding is null ? null : new Vector(c.Embedding)
        }).ToList();

        remaining.InsertRange(Math.Clamp(insertAt, 0, remaining.Count), newEntities);
        for (var i = 0; i < remaining.Count; i++)
            remaining[i].ChunkIndex = i;

        foreach (var entity in newEntities)
            db.Chunks.Add(entity);

        doc.ChunkCount = remaining.Count;
        var changedNodes = toRemove.Select(chunk => chunk.NodeId)
            .Concat(newEntities.Select(chunk => chunk.NodeId)).ToList();
        if (existingIds.Count > 0 && proposedNodes is not null)
            changedNodes.AddRange(proposedNodes.Select(node => node.ParentId));
        await InvalidateSummariesAsync(doc, changedNodes, ct);
        await db.SaveChangesAsync(ct);

        return newEntities.Select(e => new DocumentChunk
        {
            Id = e.Id,
            DocumentId = e.DocumentId,
            ChunkIndex = e.ChunkIndex,
            NodeId = e.NodeId,
            Content = e.Content,
            SectionTitle = e.SectionTitle,
            PageNumber = e.PageNumber,
            SourceMetaJson = e.SourceMetaJson,
            TokenEstimate = e.TokenEstimate,
            IsOcr = e.IsOcr,
            OcrConfidence = e.OcrConfidence,
            NeedsReview = e.NeedsReview
        }).ToList();
    }

    Task<OcrCacheEntry?> IOcrCacheStore.GetAsync(Guid tenantId, string imageHash, string provider, string model, CancellationToken ct)
        => db.OcrCacheEntries.AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.ImageHash == imageHash && x.Provider == provider && x.Model == model, ct);

    async Task IOcrCacheStore.SetAsync(OcrCacheEntry entry, CancellationToken ct)
    {
        if (entry.TenantId == Guid.Empty)
            entry.TenantId = tenantContext.TenantId;

        var existing = await db.OcrCacheEntries
            .FirstOrDefaultAsync(x => x.TenantId == entry.TenantId && x.ImageHash == entry.ImageHash && x.Provider == entry.Provider && x.Model == entry.Model, ct);
        if (existing is null)
        {
            db.OcrCacheEntries.Add(entry);
        }
        else
        {
            existing.MarkdownText = entry.MarkdownText;
            existing.Confidence = entry.Confidence;
            existing.Warning = entry.Warning;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task SaveJobAsync(IngestionJob job, CancellationToken ct = default)
    {
        if (job.TenantId == Guid.Empty)
            job.TenantId = tenantContext.TenantId;

        if (db.ChangeTracker.Entries<IngestionJob>().FirstOrDefault(e => e.Entity.Id == job.Id) is { } tracked)
            tracked.CurrentValues.SetValues(job);
        else
        {
            var exists = await db.IngestionJobs.IgnoreQueryFilters().AnyAsync(j => j.Id == job.Id, ct);
            if (!exists) db.IngestionJobs.Add(job);
            else db.IngestionJobs.Update(job);
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    public Task<IngestionJob?> GetJobAsync(Guid jobId, CancellationToken ct = default)
        => db.IngestionJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);

    public async Task<IReadOnlyDictionary<Guid, IngestionJob>> GetLatestJobsByDocumentIdsAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken ct = default)
    {
        if (documentIds.Count == 0) return new Dictionary<Guid, IngestionJob>();
        var jobs = await db.IngestionJobs.AsNoTracking()
            .Where(j => documentIds.Contains(j.DocumentId))
            .OrderByDescending(j => j.CreatedAtUtc)
            .ToListAsync(ct);
        var latest = new Dictionary<Guid, IngestionJob>();
        foreach (var job in jobs)
            latest.TryAdd(job.DocumentId, job);
        return latest;
    }

    public async Task<IReadOnlyList<IngestionJob>> ListPendingJobsAsync(CancellationToken ct = default)
        => await db.IngestionJobs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(j => j.Status == IngestionJobStatus.Queued || j.Status == IngestionJobStatus.Processing)
            .OrderBy(j => j.CreatedAtUtc)
            .ToListAsync(ct);

    public async Task SaveAccountAsync(ProvisionedAccount account, CancellationToken ct = default)
    {
        var exists = await db.ProvisionedAccounts.AnyAsync(a => a.Id == account.Id, ct);
        if (!exists) db.ProvisionedAccounts.Add(account);
        else db.ProvisionedAccounts.Update(account);
        await db.SaveChangesAsync(ct);
    }

    public Task<ProvisionedAccount?> GetAccountByIdAsync(Guid accountId, CancellationToken ct = default)
        => db.ProvisionedAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct);

    public Task<ProvisionedAccount?> GetAccountByTokenHashAsync(string tokenHash, CancellationToken ct = default)
        => db.ProvisionedAccounts.FirstOrDefaultAsync(a => a.InviteTokenHash == tokenHash, ct);

    public Task<ProvisionedAccount?> GetAccountByEmailAsync(string normalizedEmail, CancellationToken ct = default)
        => db.ProvisionedAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Email == normalizedEmail, ct);

    public async Task<IReadOnlyList<ProvisionedAccount>> ListAccountsAsync(CancellationToken ct = default)
        => await db.ProvisionedAccounts.AsNoTracking().OrderByDescending(a => a.CreatedAtUtc).ToListAsync(ct);

    public async Task<QuotaCheckResult> TryConsumeAccountRequestAsync(Guid accountId, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var nextReset = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);

        await db.ProvisionedAccounts
            .Where(a => a.Id == accountId && a.QuotaResetAtUtc <= now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.RequestsUsedToday, 0)
                .SetProperty(a => a.QuotaResetAtUtc, nextReset), ct);

        var updated = await db.ProvisionedAccounts
            .Where(a => a.Id == accountId && !a.IsRevoked && a.ExpiresAtUtc > now && a.RequestsUsedToday < a.MaxRequestsPerDay)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.RequestsUsedToday, a => a.RequestsUsedToday + 1), ct);

        var acct = await db.ProvisionedAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (acct is null || acct.IsRevoked)
            return new QuotaCheckResult(false, "account_revoked");
        if (acct.ExpiresAtUtc <= now)
            return new QuotaCheckResult(false, "account_expired", ExpiresAtUtc: acct.ExpiresAtUtc);
        if (updated == 0)
            return new QuotaCheckResult(false, "quota_exceeded", 0, acct.MaxRequestsPerDay, acct.QuotaResetAtUtc, acct.ExpiresAtUtc);

        return new QuotaCheckResult(
            true,
            RemainingToday: Math.Max(0, acct.MaxRequestsPerDay - acct.RequestsUsedToday),
            MaxRequestsPerDay: acct.MaxRequestsPerDay,
            ResetAtUtc: acct.QuotaResetAtUtc,
            ExpiresAtUtc: acct.ExpiresAtUtc);
    }

    public async Task<IReadOnlyList<StudioArtifact>> ListArtifactsAsync(Guid notebookId, CancellationToken ct = default)
        => await db.StudioArtifacts.AsNoTracking()
            .Where(a => a.NotebookId == notebookId)
            .OrderByDescending(a => a.CreatedAtUtc)
            .ToListAsync(ct);

    public async Task SaveArtifactAsync(StudioArtifact artifact, CancellationToken ct = default)
    {
        artifact.TenantId = tenantContext.TenantId;
        db.StudioArtifacts.Add(artifact);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<Note>> ListNotesAsync(Guid notebookId, CancellationToken ct = default)
        => await db.Notes.AsNoTracking()
            .Where(n => n.NotebookId == notebookId)
            .OrderByDescending(n => n.CreatedAtUtc)
            .ToListAsync(ct);

    public Task<Note?> GetNoteAsync(Guid noteId, CancellationToken ct = default)
        => db.Notes.FirstOrDefaultAsync(n => n.Id == noteId, ct);

    public async Task SaveNoteAsync(Note note, CancellationToken ct = default)
    {
        note.TenantId = tenantContext.TenantId;
        var exists = await db.Notes.AnyAsync(n => n.Id == note.Id, ct);
        if (!exists) db.Notes.Add(note);
        else db.Notes.Update(note);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteNoteAsync(Guid noteId, CancellationToken ct = default)
        => await db.Notes.Where(n => n.Id == noteId).ExecuteDeleteAsync(ct) > 0;

    public async Task<IReadOnlyList<ChatSession>> ListChatSessionsAsync(Guid notebookId, CancellationToken ct = default)
        => await db.ChatSessions.AsNoTracking()
            .Where(s => s.NotebookId == notebookId)
            .OrderByDescending(s => s.UpdatedAtUtc)
            .ToListAsync(ct);

    public Task<ChatSession?> GetChatSessionAsync(Guid sessionId, CancellationToken ct = default)
        => db.ChatSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public async Task SaveChatSessionAsync(ChatSession session, CancellationToken ct = default)
    {
        if (session.TenantId == Guid.Empty) session.TenantId = tenantContext.TenantId;
        var exists = await db.ChatSessions.AnyAsync(s => s.Id == session.Id, ct);
        if (!exists) db.ChatSessions.Add(session);
        else db.ChatSessions.Update(session);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteChatSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        await db.ChatMessages.Where(m => m.SessionId == sessionId).ExecuteDeleteAsync(ct);
        return await db.ChatSessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync(ct) > 0;
    }

    public async Task<IReadOnlyList<StoredChatMessage>> ListChatMessagesAsync(Guid sessionId, CancellationToken ct = default)
        => await db.ChatMessages.AsNoTracking()
            .Where(m => m.SessionId == sessionId)
            .OrderBy(m => m.CreatedAtUtc)
            .ToListAsync(ct);

    public async Task SaveChatMessageAsync(StoredChatMessage message, CancellationToken ct = default)
    {
        if (message.TenantId == Guid.Empty) message.TenantId = tenantContext.TenantId;
        db.ChatMessages.Add(message);
        await db.SaveChangesAsync(ct);
    }

    public async Task SaveEvalRunAsync(EvalRun run, CancellationToken ct = default)
    {
        if (run.TenantId == Guid.Empty) run.TenantId = tenantContext.TenantId;
        db.EvalRuns.Add(run);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<EvalRun>> ListEvalRunsAsync(int limit = 20, CancellationToken ct = default)
        => await db.EvalRuns.AsNoTracking()
            .OrderByDescending(e => e.CreatedAtUtc)
            .Take(limit)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<RetrievalResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK,
        Guid? documentIdFilter = null,
        Guid? notebookId = null,
        IReadOnlyList<Guid>? documentIds = null,
        CancellationToken ct = default,
        IReadOnlyList<Guid>? selectedNodeIds = null,
        bool vectorOnly = false)
    {
        var candidateLimit = Math.Max(topK * 3, 15);
        var queryVector = new Vector(queryEmbedding);

        var scope = new RetrievalScope(notebookId, documentIdFilter, documentIds, selectedNodeIds);
        var baseQuery = ScopedChunks(scope);

        var routed = vectorOnly
            ? []
            : await RouteDocumentScoresAsync(query, queryEmbedding, scope, Math.Clamp(topK, 3, 5), ct);
        var routedDocIds = routed.Select(r => r.DocumentId).ToArray();
        var docBoosts = routed.Count > 0 ? routed.ToDictionary(r => r.DocumentId, r => r.Score) : null;

        async Task<List<RetrievalResult>> QueryVectorAsync(IQueryable<DocumentChunkEntity> source, int limit)
        {
            var rows = await source
                .Where(c => c.Embedding != null)
                .Select(c => new
                {
                    c.Id,
                    c.DocumentId,
                    FileName = c.Document!.FileName,
                    c.ChunkIndex,
                    c.Content,
                    c.SectionTitle,
                    c.PageNumber,
                    c.IsOcr,
                    c.OcrConfidence,
                    c.NeedsReview,
                    c.NodeId,
                    c.SourceMetaJson,
                    Distance = c.Embedding!.CosineDistance(queryVector)
                })
                .OrderBy(x => x.Distance)
                .Take(limit)
                .ToListAsync(ct);

            return rows.Select(x => new RetrievalResult(
                x.Id,
                x.DocumentId,
                x.FileName,
                x.ChunkIndex,
                x.Content,
                x.SectionTitle,
                x.PageNumber,
                VectorScore: Math.Max(0, 1.0 - x.Distance),
                LexicalScore: 0,
                RrfScore: 0,
                IsOcr: x.IsOcr,
                OcrConfidence: x.OcrConfidence,
                NeedsReview: x.NeedsReview,
                NodeId: x.NodeId,
                SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson)))
                .ToList();
        }

        List<RetrievalResult> vectorResults;
        if (routedDocIds.Length > 0)
        {
            var routedLimit = Math.Max(topK * 2, 12);
            var routedVector = await QueryVectorAsync(baseQuery.Where(c => routedDocIds.Contains(c.DocumentId)), routedLimit);
            var globalVector = await QueryVectorAsync(baseQuery, candidateLimit);
            vectorResults = routedVector
                .Concat(globalVector)
                .DistinctBy(x => x.ChunkId)
                .Take(candidateLimit)
                .ToList();
        }
        else
        {
            vectorResults = await QueryVectorAsync(baseQuery, candidateLimit);
        }

        if (vectorOnly) return vectorResults.Take(topK).ToArray();

        async Task<List<RetrievalResult>> QueryLexicalAsync(IQueryable<DocumentChunkEntity> source, int limit)
            => AccentInsensitiveText.HasCjk(query)
                ? await SearchCjkLexicalAsync(source, query, limit, ct)
                : await SearchCascadingUnaccentFtsAsync(source, query, topK, limit, ct);

        List<RetrievalResult> lexicalResults;
        if (routedDocIds.Length > 0)
        {
            var routedLexical = await QueryLexicalAsync(
                baseQuery.Where(c => routedDocIds.Contains(c.DocumentId)),
                Math.Max(topK * 2, 12));
            var globalLexical = await QueryLexicalAsync(baseQuery, candidateLimit);
            lexicalResults = routedLexical
                .Concat(globalLexical)
                .DistinctBy(x => x.ChunkId)
                .Take(candidateLimit)
                .ToList();
        }
        else
        {
            lexicalResults = await QueryLexicalAsync(baseQuery, candidateLimit);
        }

        return ReciprocalRankFusion.Fuse(
            vectorResults,
            lexicalResults,
            topK,
            vectorWeight: 1.0,
            lexicalWeight: 0.72,
            documentBoosts: docBoosts);
    }

    private async Task<List<RetrievalResult>> SearchCjkLexicalAsync(
        IQueryable<DocumentChunkEntity> baseQuery,
        string query,
        int candidateLimit,
        CancellationToken ct)
    {
        foreach (var term in AccentInsensitiveText.CjkTerms(query))
        {
            var literal = term.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
            var pattern = $"%{literal}%";
            baseQuery = baseQuery.Where(c => EF.Functions.ILike(c.Content, pattern, "!"));
        }

        var hits = await baseQuery
            .Select(c => new
            {
                c.Id,
                c.DocumentId,
                FileName = c.Document!.FileName,
                c.ChunkIndex,
                c.Content,
                c.SectionTitle,
                c.PageNumber,
                c.IsOcr,
                c.OcrConfidence,
                c.NeedsReview,
                c.NodeId,
                c.SourceMetaJson
            })
            .OrderBy(x => x.Id)
            .Take(candidateLimit)
            .ToListAsync(ct);

        return hits.Select(x => new RetrievalResult(
            x.Id, x.DocumentId, x.FileName, x.ChunkIndex, x.Content, x.SectionTitle, x.PageNumber,
            VectorScore: 0, LexicalScore: 1.0, RrfScore: 0,
            IsOcr: x.IsOcr, OcrConfidence: x.OcrConfidence, NeedsReview: x.NeedsReview,
            NodeId: x.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson)))
            .ToList();
    }

    private async Task<List<RetrievalResult>> SearchCascadingUnaccentFtsAsync(
        IQueryable<DocumentChunkEntity> baseQuery,
        string query,
        int topK,
        int candidateLimit,
        CancellationToken ct)
    {
        var terms = AccentInsensitiveText.ExtractQueryTerms(query);
        if (terms.Length == 0) return [];

        var andExpr = string.Join(" & ", terms);
        var tierAHits = await baseQuery
            .Where(c => EF.Functions.ToTsVector("simple", DocMindDbContext.ImmutableUnaccent(c.Content))
                .Matches(EF.Functions.ToTsQuery("simple", andExpr)))
            .Select(c => new
            {
                c.Id,
                c.DocumentId,
                FileName = c.Document!.FileName,
                c.ChunkIndex,
                c.Content,
                c.SectionTitle,
                c.PageNumber,
                c.IsOcr,
                c.OcrConfidence,
                c.NeedsReview,
                c.NodeId,
                c.SourceMetaJson,
                Rank = (double)EF.Functions.ToTsVector("simple", DocMindDbContext.ImmutableUnaccent(c.Content))
                    .RankCoverDensity(EF.Functions.ToTsQuery("simple", andExpr), NpgsqlTsRankingNormalization.DivideByItselfPlusOne)
            })
            .OrderByDescending(x => x.Rank).ThenBy(x => x.Id)
            .Take(candidateLimit)
            .ToListAsync(ct);

        var results = tierAHits.Select(x => new RetrievalResult(
            x.Id, x.DocumentId, x.FileName, x.ChunkIndex, x.Content, x.SectionTitle, x.PageNumber,
            VectorScore: 0, LexicalScore: x.Rank, RrfScore: 0,
            IsOcr: x.IsOcr, OcrConfidence: x.OcrConfidence, NeedsReview: x.NeedsReview,
            NodeId: x.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson)))
            .ToList();

        if (terms.Length <= 4 && results.Count > 0)
            return results;

        var needsRelaxed = (results.Count == 0 && terms.Length >= 2)
            || (terms.Length >= 5 && results.Count < Math.Min(topK, 3));
        if (needsRelaxed && results.Count < candidateLimit)
        {
            var remaining = candidateLimit - results.Count;
            var tierAIds = results.Select(r => r.ChunkId).ToArray();
            var orExpr = string.Join(" | ", terms);
            var quorum = Math.Max(2, (int)Math.Ceiling(terms.Length * 0.4));
            var quorumPredicate = BuildDistinctTermQuorumPredicate(terms, quorum);

            var tierBHits = await baseQuery
                .Where(c => !tierAIds.Contains(c.Id)
                    && EF.Functions.ToTsVector("simple", DocMindDbContext.ImmutableUnaccent(c.Content))
                        .Matches(EF.Functions.ToTsQuery("simple", orExpr)))
                .Where(quorumPredicate)
                .Select(c => new
                {
                    c.Id,
                    c.DocumentId,
                    FileName = c.Document!.FileName,
                    c.ChunkIndex,
                    c.Content,
                    c.SectionTitle,
                    c.PageNumber,
                    c.IsOcr,
                    c.OcrConfidence,
                    c.NeedsReview,
                    c.NodeId,
                    c.SourceMetaJson,
                    Rank = (double)EF.Functions.ToTsVector("simple", DocMindDbContext.ImmutableUnaccent(c.Content))
                        .RankCoverDensity(EF.Functions.ToTsQuery("simple", orExpr), NpgsqlTsRankingNormalization.DivideByItselfPlusOne)
                })
                .OrderByDescending(x => x.Rank).ThenBy(x => x.Id)
                .Take(remaining)
                .ToListAsync(ct);

            var tierACeiling = results.Count > 0 ? results.Min(r => r.LexicalScore) * 0.9 : 1.0;
            foreach (var x in tierBHits)
            {
                results.Add(new RetrievalResult(
                    x.Id, x.DocumentId, x.FileName, x.ChunkIndex, x.Content, x.SectionTitle, x.PageNumber,
                    VectorScore: 0, LexicalScore: Math.Min(x.Rank * 0.5, tierACeiling), RrfScore: 0,
                    IsOcr: x.IsOcr, OcrConfidence: x.OcrConfidence, NeedsReview: x.NeedsReview,
                    NodeId: x.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson)));
            }
        }

        if (results.Count == 0)
            return await RunOptionalTrigramOrCodeFallbackAsync(baseQuery, terms, candidateLimit, ct);

        return results;
    }

    private async Task<List<RetrievalResult>> RunOptionalTrigramOrCodeFallbackAsync(
        IQueryable<DocumentChunkEntity> baseQuery,
        string[] terms,
        int candidateLimit,
        CancellationToken ct)
    {
        var hasPgTrgm = await db.Database
            .SqlQueryRaw<bool>("SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm') AS \"Value\"")
            .SingleAsync(ct);

        if (hasPgTrgm)
        {
            var folded = string.Join(' ', terms);
            if (folded.Length >= 3)
            {
                var trgmHits = await baseQuery
                    .Where(c => EF.Functions.TrigramsAreWordSimilar(folded, DocMindDbContext.ImmutableUnaccent(c.Content)))
                    .Select(c => new
                    {
                        c.Id,
                        c.DocumentId,
                        FileName = c.Document!.FileName,
                        c.ChunkIndex,
                        c.Content,
                        c.SectionTitle,
                        c.PageNumber,
                        c.IsOcr,
                        c.OcrConfidence,
                        c.NeedsReview,
                        c.NodeId,
                        c.SourceMetaJson,
                        Score = (double)EF.Functions.TrigramsWordSimilarity(folded, DocMindDbContext.ImmutableUnaccent(c.Content))
                    })
                    .OrderByDescending(x => x.Score).ThenBy(x => x.Id)
                    .Take(candidateLimit)
                    .ToListAsync(ct);

                if (trgmHits.Count > 0)
                {
                    return trgmHits.Select(x => new RetrievalResult(
                        x.Id, x.DocumentId, x.FileName, x.ChunkIndex, x.Content, x.SectionTitle, x.PageNumber,
                        VectorScore: 0, LexicalScore: x.Score * 0.25, RrfScore: 0,
                        IsOcr: x.IsOcr, OcrConfidence: x.OcrConfidence, NeedsReview: x.NeedsReview,
                        NodeId: x.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson)))
                        .ToList();
                }
            }
        }

        // Last-resort code/identifier substring fallback (uses IX_document_chunks_Content_unaccent_trgm when pg_trgm exists).
        var codeToken = terms.FirstOrDefault(t => t.Any(char.IsDigit) && t.Length >= 3);
        if (codeToken is null) return [];

        var escaped = codeToken.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
        var pattern = $"%{escaped}%";
        var codeHits = await baseQuery
            .Where(c => EF.Functions.ILike(DocMindDbContext.ImmutableUnaccent(c.Content), pattern, "!"))
            .Select(c => new
            {
                c.Id,
                c.DocumentId,
                FileName = c.Document!.FileName,
                c.ChunkIndex,
                c.Content,
                c.SectionTitle,
                c.PageNumber,
                c.IsOcr,
                c.OcrConfidence,
                c.NeedsReview,
                c.NodeId,
                c.SourceMetaJson
            })
            .OrderBy(x => x.Id)
            .Take(candidateLimit)
            .ToListAsync(ct);

        return codeHits.Select(x => new RetrievalResult(
            x.Id, x.DocumentId, x.FileName, x.ChunkIndex, x.Content, x.SectionTitle, x.PageNumber,
            VectorScore: 0, LexicalScore: 0.1, RrfScore: 0,
            IsOcr: x.IsOcr, OcrConfidence: x.OcrConfidence, NeedsReview: x.NeedsReview,
            NodeId: x.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson)))
            .ToList();
    }

    private static Expression<Func<DocumentChunkEntity, bool>> BuildDistinctTermQuorumPredicate(
        IReadOnlyList<string> terms,
        int quorum)
    {
        var param = Expression.Parameter(typeof(DocumentChunkEntity), "c");
        var contentProp = Expression.Property(param, nameof(DocumentChunkEntity.Content));
        var unaccentMethod = typeof(DocMindDbContext).GetMethod(
            nameof(DocMindDbContext.ImmutableUnaccent),
            [typeof(string)])!;
        var unaccentCall = Expression.Call(null, unaccentMethod, contentProp);
        var efFunctions = Expression.Constant(EF.Functions);
        var simple = Expression.Constant("simple");
        var toTsVectorMethod = typeof(NpgsqlFullTextSearchDbFunctionsExtensions).GetMethod(
            nameof(NpgsqlFullTextSearchDbFunctionsExtensions.ToTsVector),
            [typeof(DbFunctions), typeof(string), typeof(string)])!;
        var toTsQueryMethod = typeof(NpgsqlFullTextSearchDbFunctionsExtensions).GetMethod(
            nameof(NpgsqlFullTextSearchDbFunctionsExtensions.ToTsQuery),
            [typeof(DbFunctions), typeof(string), typeof(string)])!;
        var matchesMethod = typeof(NpgsqlFullTextSearchLinqExtensions).GetMethod(
            nameof(NpgsqlFullTextSearchLinqExtensions.Matches),
            [typeof(NpgsqlTsVector), typeof(NpgsqlTsQuery)])!;

        var tsvCall = Expression.Call(null, toTsVectorMethod, efFunctions, simple, unaccentCall);
        Expression? sum = null;
        foreach (var term in terms)
        {
            var tsqCall = Expression.Call(null, toTsQueryMethod, efFunctions, simple, Expression.Constant(term));
            var matchCall = Expression.Call(null, matchesMethod, tsvCall, tsqCall);
            var hit = Expression.Condition(matchCall, Expression.Constant(1), Expression.Constant(0));
            sum = sum is null ? hit : Expression.Add(sum, hit);
        }

        var body = Expression.GreaterThanOrEqual(sum ?? Expression.Constant(0), Expression.Constant(quorum));
        return Expression.Lambda<Func<DocumentChunkEntity, bool>>(body, param);
    }

    public async Task<AdminInspectorFilterData> ListInspectorDocumentsAsync(
        Guid? tenantId,
        Guid? notebookId,
        string? status,
        CancellationToken ct = default)
    {
        var notebooks = await db.Notebooks.IgnoreQueryFilters().AsNoTracking()
            .OrderByDescending(n => n.CreatedAtUtc)
            .Select(n => new { n.Id, n.TenantId, n.Title })
            .ToListAsync(ct);

        var notebookTitles = notebooks.ToDictionary(n => n.Id, n => n.Title);

        var docsQuery = db.Documents.IgnoreQueryFilters().AsNoTracking();
        if (tenantId.HasValue) docsQuery = docsQuery.Where(d => d.TenantId == tenantId.Value);
        if (notebookId.HasValue) docsQuery = docsQuery.Where(d => d.NotebookId == notebookId.Value);

        var limit = settingsProvider is not null
            ? Math.Clamp((await settingsProvider.GetCurrentAsync(ct)).InspectorListLimit, 1, 1000)
            : 200;
        var docs = await docsQuery
            .OrderByDescending(d => d.CreatedAtUtc)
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
                notebookTitles.GetValueOrDefault(d.NotebookId, d.NotebookId.ToString("D")),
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
                d.DeletedFromWorkspaceAtUtc));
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
            .FirstOrDefaultAsync(n => n.Id == doc.NotebookId, ct);
        if (notebook is null) return null;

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
                NeedsReview = c.NeedsReview
            })
            .ToListAsync(ct);

        return (doc, notebook, latestJob, chunks);
    }
}
