using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore(
    DocMindDbContext db,
    ITenantContext tenantContext,
    ISystemSettingsProvider? settingsProvider = null) : IDocumentStore, IOcrCacheStore, IEmbeddingCacheStore, IPageChunkStore, IOcrUsageStore, IAccountUsageStore, IAccountLifecycleStore, IDocumentTreeStore, IStructuredTableStore, IAdminOcrInspectorStore
{
    private const int MaxListResults = 500;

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

    public async Task<bool> TryCreateNotebookAsync(Notebook notebook, int? maxNotebooks, CancellationToken ct = default)
    {
        if (maxNotebooks is not int limit)
        {
            await SaveNotebookAsync(notebook, ct);
            return true;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var lockKey = $"nb:{tenantContext.TenantId:N}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({lockKey}))", ct);
        var existingCount = await db.Notebooks.CountAsync(ct);
        if (existingCount >= limit)
            return false;

        notebook.TenantId = tenantContext.TenantId;
        db.Notebooks.Add(notebook);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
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
        await db.Documents.Where(doc => doc.NotebookId == id).ExecuteDeleteAsync(ct);
        await CleanupNotebookWorkspaceEntitiesAsync(id, ct);
        var deleted = await db.Notebooks.Where(notebook => notebook.Id == id).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        return deleted > 0;
    }

    public async Task<bool> DismissNotebookFromWorkspaceAsync(Guid id, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Notebooks.AnyAsync(notebook => notebook.Id == id, ct)) return false;
        await LockNotebookAsync(id, ct);
        var now = DateTimeOffset.UtcNow;

        // Soft-dismiss all documents inside the notebook and preserve completed/failed job logs for Admin OCR Inspector.
        await db.Documents
            .Where(doc => doc.NotebookId == id && doc.DeletedFromWorkspaceAtUtc == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.DeletedFromWorkspaceAtUtc, now)
                .SetProperty(d => d.IsActive, false)
                .SetProperty(d => d.IsSelected, false)
                .SetProperty(d => d.SummaryPending, false), ct);

        await NullStaleVectorsForNotebookAsync(id, ct);

        await db.IngestionJobs
            .Where(job => job.NotebookId == id && (job.Status == IngestionJobStatus.Queued
                || job.Status == IngestionJobStatus.Uploading || job.Status == IngestionJobStatus.Processing))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, IngestionJobStatus.Failed)
                .SetProperty(j => j.ErrorMessage, "Notebook deleted from workspace.")
                .SetProperty(j => j.CompletedAtUtc, now)
                .SetProperty(j => j.LeaseId, (Guid?)null)
                .SetProperty(j => j.LockedUntilUtc, (DateTimeOffset?)null), ct);

        await CleanupNotebookWorkspaceEntitiesAsync(id, ct);
        var deleted = await db.Notebooks.Where(notebook => notebook.Id == id).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        return deleted > 0;
    }

    private async Task CleanupNotebookWorkspaceEntitiesAsync(Guid notebookId, CancellationToken ct)
    {
        var sessionIds = db.ChatSessions.Where(s => s.NotebookId == notebookId).Select(s => s.Id);
        await db.ChatMessages.Where(m => sessionIds.Contains(m.SessionId)).ExecuteDeleteAsync(ct);
        await db.ChatSessions.Where(s => s.NotebookId == notebookId).ExecuteDeleteAsync(ct);
        await db.Notes.Where(n => n.NotebookId == notebookId).ExecuteDeleteAsync(ct);
        await db.StudioArtifacts.Where(a => a.NotebookId == notebookId).ExecuteDeleteAsync(ct);
    }

    public Task<KnowledgeDocument?> FindByHashAsync(string contentHash, Guid notebookId, CancellationToken ct = default)
        => db.Documents.AsNoTracking().FirstOrDefaultAsync(
            d => d.NotebookId == notebookId && d.ContentHash == contentHash && d.DeletedFromWorkspaceAtUtc == null, ct);

    public Task<KnowledgeDocument?> GetMetadataAsync(Guid id, CancellationToken ct = default)
        => db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id && d.DeletedFromWorkspaceAtUtc == null, ct);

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
            existing.EmbeddingSignature = document.EmbeddingSignature ?? existing.EmbeddingSignature;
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

        await NullStaleVectorsForDocumentAsync(id, ct);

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

        // Lock parent notebook row if still present; orphaned soft-deleted docs from deleted notebooks remain purgeable.
        await db.Notebooks.FromSqlInterpolated($"""
            SELECT * FROM notebooks WHERE "Id" = {doc.NotebookId} AND "TenantId" = {tenantContext.TenantId} FOR UPDATE
            """).AsNoTracking().SingleOrDefaultAsync(ct);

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

        var poolLimit = Math.Clamp(limit * 4, limit, 160);
        var pool = await query
            .OrderBy(c => c.ChunkIndex)
            .ThenBy(c => c.DocumentId)
            .Take(poolLimit)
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

        if (pool.Count <= limit) return pool;
        var queues = pool.GroupBy(c => c.DocumentId).Select(g => new Queue<DocumentChunk>(g)).ToList();
        var balanced = new List<DocumentChunk>(limit);
        while (balanced.Count < limit && queues.Count > 0)
        {
            for (var i = 0; i < queues.Count && balanced.Count < limit; i++)
            {
                if (queues[i].Count > 0)
                    balanced.Add(queues[i].Dequeue());
            }
            queues.RemoveAll(q => q.Count == 0);
        }
        return balanced;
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

        var id = entry.Id == Guid.Empty ? Guid.NewGuid() : entry.Id;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ocr_cache_entries ("Id", "TenantId", "ImageHash", "Provider", "Model", "MarkdownText", "Confidence", "Warning", "CreatedAtUtc")
            VALUES ({id}, {entry.TenantId}, {entry.ImageHash}, {entry.Provider}, {entry.Model}, {entry.MarkdownText}, {entry.Confidence}, {entry.Warning}, {entry.CreatedAtUtc})
            ON CONFLICT ("TenantId", "ImageHash", "Provider", "Model") DO UPDATE SET
                "MarkdownText" = EXCLUDED."MarkdownText",
                "Confidence" = EXCLUDED."Confidence",
                "Warning" = EXCLUDED."Warning"
            """, ct);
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
            .Take(MaxListResults)
            .ToListAsync(ct);

    private async Task NullStaleVectorsForDocumentAsync(Guid documentId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE document_chunks SET "Embedding" = NULL WHERE "DocumentId" = {documentId} AND "Embedding" IS NOT NULL""", ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE document_nodes SET "SummaryEmbedding" = NULL WHERE "DocumentId" = {documentId} AND "SummaryEmbedding" IS NOT NULL""", ct);
    }

    private async Task NullStaleVectorsForNotebookAsync(Guid notebookId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE document_chunks c SET "Embedding" = NULL
            FROM documents d
            WHERE c."DocumentId" = d."Id" AND d."NotebookId" = {notebookId}
              AND d."TenantId" = {tenantContext.TenantId} AND c."Embedding" IS NOT NULL
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE document_nodes SET "SummaryEmbedding" = NULL WHERE "NotebookId" = {notebookId} AND "TenantId" = {tenantContext.TenantId} AND "SummaryEmbedding" IS NOT NULL""", ct);
    }
}
