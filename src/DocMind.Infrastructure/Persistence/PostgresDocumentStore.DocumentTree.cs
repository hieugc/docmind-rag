using System.Data;
using System.Linq.Expressions;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore
{
    public async Task<DocumentTreeSnapshot?> GetTreeAsync(Guid documentId, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var document = await db.Documents.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == documentId && d.DeletedFromWorkspaceAtUtc == null, ct);
        if (document is null) return null;
        var nodes = await db.Nodes.AsNoTracking().Where(node => node.DocumentId == documentId)
            .OrderBy(node => node.OrderIndex).ToListAsync(ct);
        var chunks = await LoadTreeChunksAsync(db.Chunks.Where(chunk => chunk.DocumentId == documentId), ct);
        await tx.CommitAsync(ct);
        return new DocumentTreeSnapshot(document, nodes.ConvertAll(node => node.ToDomain()), chunks);
    }

    public async Task<bool> ReplaceTreeAsync(DocumentTreeSnapshot snapshot, CancellationToken ct = default)
    {
        var documentId = snapshot.Document.Id;
        var revision = snapshot.Document.TreeRevision;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Documents.Where(d => d.Id == documentId && d.TreeRevision == revision)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.TreeRevision, revision + 1)
                .SetProperty(d => d.SummaryPending, true), ct) != 1)
        {
            return false;
        }

        await db.Chunks.Where(c => c.DocumentId == documentId)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.NodeId, (Guid?)null), ct);
        await db.Nodes.Where(node => node.DocumentId == documentId).ExecuteDeleteAsync(ct);
        db.Nodes.AddRange(snapshot.Nodes.Select(DocumentNodeEntity.FromDomain));
        await db.SaveChangesAsync(ct);

        var assignments = snapshot.Chunks.ToDictionary(chunk => chunk.Id);
        var existing = await db.Chunks.Where(chunk => chunk.DocumentId == documentId).ToListAsync(ct);
        foreach (var chunk in existing)
        {
            if (!assignments.TryGetValue(chunk.Id, out var assignment)) continue;
            chunk.NodeId = assignment.NodeId;
            chunk.SourceMetaJson = assignment.SourceMetaJson;
        }
        if (snapshot.RebuiltSheets is not null)
        {
            await db.Sheets.Where(sheet => sheet.DocumentId == documentId).ExecuteDeleteAsync(ct);
            db.Sheets.AddRange(snapshot.RebuiltSheets);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return true;
    }

    public async Task<bool> PublishSummariesAsync(Guid documentId, long revision, IReadOnlyList<DocumentNode> nodes, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Documents.Where(d => d.Id == documentId && d.TreeRevision == revision && d.SummaryPending)
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.SummaryPending, false)
                .SetProperty(d => d.SummaryLeaseId, (Guid?)null)
                .SetProperty(d => d.SummaryLockedUntilUtc, (DateTimeOffset?)null), ct) != 1)
        {
            return false;
        }
        var summaries = nodes.ToDictionary(node => node.Id);
        var stored = await db.Nodes.Where(node => node.DocumentId == documentId).ToListAsync(ct);
        foreach (var entity in stored)
        {
            var summary = summaries[entity.Id];
            entity.SummaryText = summary.SummaryText;
            entity.SummaryEmbedding = summary.SummaryEmbedding is null ? null : new Vector(summary.SummaryEmbedding);
            entity.SourceMetaJson = summary.SourceMetaJson;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<PendingDocumentTree>> ListPendingSummariesAsync(CancellationToken ct = default)
    {
        const int maxSummaryAttempts = 5;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE documents
            SET "SummaryPending" = false,
                "SummaryLeaseId" = NULL,
                "SummaryLockedUntilUtc" = NULL
            WHERE "SummaryPending" = true
              AND "SummaryAttempts" >= {maxSummaryAttempts}
              AND ("SummaryLockedUntilUtc" IS NULL OR "SummaryLockedUntilUtc" <= clock_timestamp())
            """, ct);

        var leaseId = Guid.NewGuid();
        var claimed = await db.Database.SqlQuery<PendingDocumentTree>($"""
            WITH candidate AS (
                SELECT "Id" FROM documents
                WHERE "SummaryPending" = true
                  AND "Status" = {(int)DocumentStatus.Indexed}
                  AND "DeletedFromWorkspaceAtUtc" IS NULL
                  AND "SummaryAttempts" < {maxSummaryAttempts}
                  AND ("SummaryLockedUntilUtc" IS NULL OR "SummaryLockedUntilUtc" <= clock_timestamp())
                  AND NOT EXISTS (
                      SELECT 1 FROM ingestion_jobs j
                      WHERE j."TenantId" = documents."TenantId"
                        AND j."Status" IN ({(int)IngestionJobStatus.Queued}, {(int)IngestionJobStatus.Processing})
                  )
                ORDER BY "CreatedAtUtc", "Id"
                LIMIT 16
                FOR UPDATE SKIP LOCKED
            )
            UPDATE documents d
            SET "SummaryLeaseId" = {leaseId},
                "SummaryLockedUntilUtc" = clock_timestamp() + interval '5 minutes'
            FROM candidate
            WHERE d."Id" = candidate."Id"
            RETURNING d."TenantId", d."Id" AS "DocumentId", d."OwnerUserId"
            """).ToListAsync(ct);
        return claimed;
    }

    public async Task<bool> IsValidSelectionAsync(RetrievalScope scope, CancellationToken ct = default)
    {
        if (scope.NodeIds is not { Count: > 0 } requested) return true;
        var ids = requested.Distinct().ToArray();
        var documents = ScopedDocuments(scope);
        var nodes = await db.Nodes.CountAsync(node => ids.Contains(node.Id)
            && documents.Any(doc => doc.Id == node.DocumentId), ct);
        var legacy = await documents.CountAsync(doc => ids.Contains(doc.Id)
            && !db.Nodes.Any(node => node.DocumentId == doc.Id), ct);
        return nodes + legacy == ids.Length;
    }

    public async Task<IReadOnlyList<RetrievalResult>> ExpandContextAsync(
        IReadOnlyList<RetrievalResult> hits, RetrievalScope scope, int evidenceLimit, CancellationToken ct = default)
    {
        var hitIds = hits.Select(hit => hit.NodeId).OfType<Guid>().Distinct().ToArray();
        if (hitIds.Length == 0) return hits;

        var scopedDocuments = ScopedDocuments(scope);
        var nodes = db.Nodes.AsNoTracking().Where(n => scopedDocuments.Any(doc => doc.Id == n.DocumentId));
        var ancestors = await nodes.Where(n => nodes.Any(hit => hitIds.Contains(hit.Id) && hit.Path.IsDescendantOf(n.Path)))
            .ToListAsync(ct);
        var nodesById = ancestors.ToDictionary(node => node.Id, node => node.ToDomain());
        var tableIds = nodesById.Values.Where(DocumentTreeContext.IsTableNode).Select(n => n.Id).ToHashSet();
        var windowParameter = Expression.Parameter(typeof(DocumentChunkEntity), "chunk");
        Expression? eligible = null;
        var maxNeighbors = 0;
        foreach (var hit in hits)
        {
            var branch = DocumentTreeContext.ResolveExpansionBranch(hit.NodeId, nodesById, tableIds);
            if (branch is null) continue;

            var radius = Math.Min(evidenceLimit, tableIds.Contains(branch.Id) ? 24 : 8);
            if (radius <= 0) break;
            var first = Math.Max(0, hit.ChunkIndex - radius);
            var last = hit.ChunkIndex + radius;
            var path = new LTree(branch.Path);
            var documentId = branch.DocumentId;
            Expression<Func<DocumentChunkEntity, bool>> window = chunk => chunk.DocumentId == documentId
                && chunk.ChunkIndex >= first && chunk.ChunkIndex <= last
                && chunk.Node != null && chunk.Node.Path.IsDescendantOf(path);
            var candidate = Expression.Invoke(window, windowParameter);
            eligible = eligible is null ? candidate : Expression.OrElse(eligible, candidate);
            maxNeighbors += last - first + 1;
        }

        var budget = settingsProvider is null ? 0 : (await settingsProvider.GetCurrentAsync(ct)).EffectiveFullContextMaxTokens;
        var tokens = budget <= 0 ? DocumentTreeContext.DefaultTokenBudget : Math.Clamp(budget / 2, 2048, 8192);
        if (eligible is null)
            return DocumentTreeContext.Expand(hits, nodesById.Values.ToArray(), [], evidenceLimit, tokens);

        var hitChunks = hits.Select(hit => hit.ChunkId).ToArray();
        var predicate = Expression.Lambda<Func<DocumentChunkEntity, bool>>(eligible, windowParameter);
        var neighbors = await ScopedChunks(scope)
            .Where(predicate)
            .Where(chunk => !hitChunks.Contains(chunk.Id))
            .OrderBy(chunk => chunk.ChunkIndex).ThenBy(chunk => chunk.Id).Take(maxNeighbors)
            .Include(chunk => chunk.Node).Include(chunk => chunk.Document).ToListAsync(ct);
        foreach (var node in neighbors.Select(chunk => chunk.Node!).DistinctBy(node => node.Id))
            if (!nodesById.ContainsKey(node.Id)) nodesById.Add(node.Id, node.ToDomain());
        return DocumentTreeContext.Expand(hits, nodesById.Values.ToArray(), neighbors.Select(ToEvidence).ToArray(), evidenceLimit, tokens);
    }

    public async Task<IReadOnlyList<RetrievalResult>> SearchSummariesAsync(
        float[] queryEmbedding, RetrievalScope scope, int topK, CancellationToken ct = default)
    {
        var activeEmbSig = await GetActiveEmbeddingSignatureAsync(ct);
        var scopedDocuments = ScopedDocuments(scope);
        if (!string.IsNullOrWhiteSpace(activeEmbSig))
            scopedDocuments = scopedDocuments.Where(doc => doc.EmbeddingSignature == activeEmbSig);
        var nodes = db.Nodes.AsNoTracking().Where(node => scopedDocuments.Any(doc => doc.Id == node.DocumentId));
        var candidates = nodes.Where(node => node.SummaryEmbedding != null && node.SummaryText != null
            && (node.NodeType == DocumentNodeType.Document || node.NodeType == DocumentNodeType.Chapter));
        if (scope.NodeIds is { } selected)
            candidates = candidates.Where(node => nodes.Any(root => selected.Contains(root.Id) && node.Path.IsDescendantOf(root.Path)));

        var embedding = new Vector(queryEmbedding);
        var ranked = await candidates.Select(node => new
            {
                node.Id, node.DocumentId, node.Path, node.SummaryText,
                Distance = node.SummaryEmbedding!.CosineDistance(embedding)
            })
            .OrderBy(node => node.Distance).ThenBy(node => node.Id).Take(topK * 4).ToListAsync(ct);

        var results = new List<RetrievalResult>();
        // Prioritize separate documents, then fill the remaining summary slots by rank.
        var diversified = ranked.DistinctBy(node => node.DocumentId).Concat(ranked).DistinctBy(node => node.Id);
        var scopedChunks = ScopedChunks(scope);
        foreach (var node in diversified.Take(topK))
        {
            var proof = await scopedChunks.Where(chunk => chunk.DocumentId == node.DocumentId &&
                    chunk.Node != null && chunk.Node.Path.IsDescendantOf(node.Path))
                .Include(chunk => chunk.Document).OrderBy(chunk => chunk.ChunkIndex).FirstOrDefaultAsync(ct);
            if (proof is not null)
                results.Add(ToEvidence(proof) with
                {
                    VectorScore = Math.Max(0, 1 - node.Distance),
                    ContextExcerpt = node.SummaryText
                });
        }
        return results.DistinctBy(hit => hit.ChunkId).ToArray();
    }

    public async Task<IReadOnlyList<RetrievalResult>?> TryGetScopedFullContextAsync(
        RetrievalScope scope, int maxTokens, CancellationToken ct = default)
    {
        if (maxTokens <= 0) return null;
        var chunks = ScopedChunks(scope);
        var totalTokens = await chunks.SumAsync(
            c => (long)(c.TokenEstimate > 0 ? c.TokenEstimate : Math.Max(1, c.Content.Length / 2)) + 60L, ct);
        if (totalTokens <= 0 || totalTokens > maxTokens) return null;

        var rows = await chunks
            .Include(c => c.Document)
            .OrderBy(c => c.DocumentId)
            .ThenBy(c => c.PageNumber ?? int.MaxValue)
            .ThenBy(c => c.ChunkIndex)
            .ToListAsync(ct);
        if (rows.Count == 0) return null;

        var docIds = rows.Select(r => r.DocumentId).Distinct().ToArray();
        var nodes = await db.Nodes.AsNoTracking()
            .Where(n => docIds.Contains(n.DocumentId))
            .ToListAsync(ct);
        var lookup = nodes.Select(n => n.ToDomain()).ToDictionary(n => n.Id);
        return rows.Select(r =>
        {
            var evidence = ToEvidence(r);
            var breadcrumb = DocumentTreeContext.BuildBreadcrumb(evidence.NodeId, lookup);
            return breadcrumb is null ? evidence : evidence with { Breadcrumb = breadcrumb };
        }).ToArray();
    }

    public async Task<IReadOnlyList<RoutedDocumentScore>> RouteDocumentScoresAsync(
        string query,
        float[] queryEmbedding,
        RetrievalScope scope,
        int maxDocuments = 4,
        CancellationToken ct = default)
    {
        if (scope.DocumentId.HasValue || scope.NodeIds is { Count: > 0 } || scope.DocumentIds is { Count: > 0 and <= 3 })
            return [];

        var scopedDocuments = ScopedDocuments(scope);
        var totalDocs = await scopedDocuments.CountAsync(ct);
        if (totalDocs <= 3) return [];

        var activeEmbSig = await GetActiveEmbeddingSignatureAsync(ct);
        var vectorDocuments = string.IsNullOrWhiteSpace(activeEmbSig)
            ? scopedDocuments
            : scopedDocuments.Where(doc => doc.EmbeddingSignature == activeEmbSig);

        var embedding = new Vector(queryEmbedding);
        var roots = await db.Nodes.AsNoTracking()
            .Where(node => vectorDocuments.Any(doc => doc.Id == node.DocumentId)
                && node.NodeType == DocumentNodeType.Document
                && node.SummaryEmbedding != null)
            .Select(node => new
            {
                node.DocumentId,
                FileName = node.Document!.FileName,
                node.SummaryText,
                node.SourceMetaJson,
                Distance = node.SummaryEmbedding!.CosineDistance(embedding)
            })
            .ToListAsync(ct);
        if (roots.Count == 0) return [];

        var queryTerms = AccentInsensitiveText.ExtractQueryTerms(query);
        var scored = new List<RoutedDocumentScore>(roots.Count);
        foreach (var root in roots)
        {
            var semanticScore = double.IsFinite(root.Distance)
                ? Math.Clamp(1.0 - root.Distance, 0.0, 1.0)
                : 0.0;
            var meta = DocumentSourceMeta.Deserialize(root.SourceMetaJson);
            var tagSource = string.Join(' ', new[]
            {
                root.FileName,
                meta?.Category ?? string.Empty,
                meta?.Tags is { Count: > 0 } ? string.Join(' ', meta.Tags) : string.Empty
            });
            var metaTerms = AccentInsensitiveText.Terms(tagSource).ToHashSet(StringComparer.Ordinal);
            var summaryTerms = AccentInsensitiveText.Terms(root.SummaryText ?? string.Empty).ToHashSet(StringComparer.Ordinal);

            var metaHits = queryTerms.Length == 0 ? 0.0 : queryTerms.Count(metaTerms.Contains) / (double)queryTerms.Length;
            var summaryHits = queryTerms.Length == 0 ? 0.0 : queryTerms.Count(summaryTerms.Contains) / (double)queryTerms.Length;
            var combined = Math.Min(1.0, semanticScore + 0.12 * metaHits + 0.05 * summaryHits);
            scored.Add(new RoutedDocumentScore(root.DocumentId, combined));
        }

        var ordered = scored.OrderByDescending(x => x.Score).ThenBy(x => x.DocumentId).ToList();
        var topScore = ordered[0].Score;
        if (topScore <= 0.12) return [];

        var threshold = Math.Max(0.15, topScore * 0.65);
        var selected = ordered
            .Where((item, index) => index == 0 || item.Score >= threshold)
            .Take(Math.Clamp(maxDocuments, 1, 8))
            .ToArray();
        return selected;
    }

    private IQueryable<KnowledgeDocument> ScopedDocuments(RetrievalScope scope)
    {
        var query = db.Documents.AsNoTracking().Where(doc =>
            doc.Status == DocumentStatus.Indexed
            && doc.IsActive
            && doc.DeletedFromWorkspaceAtUtc == null
            && doc.OcrQualityStatus != OcrQualityStatus.Rejected
            && (doc.OcrQualityStatus != OcrQualityStatus.NeedsReview
                || !db.Tenants.Any(t => t.Id == doc.TenantId && t.LowOcrQualityAction == LowOcrQualityAction.HoldForAdminReview)));
        if (scope.Filter is { } filter) query = FilterDocuments(query, filter);
        if (scope.NotebookId is Guid notebookId) query = query.Where(doc => doc.NotebookId == notebookId);
        if (scope.DocumentIds is { Count: > 0 } documents) return query.Where(doc => documents.Contains(doc.Id));
        if (scope.DocumentId is Guid documentId) return query.Where(doc => doc.Id == documentId);
        return query.Where(doc => doc.IsSelected);
    }

    private IQueryable<DocumentChunkEntity> ScopedChunks(RetrievalScope scope)
    {
        var scopedDocuments = ScopedDocuments(scope);
        var chunks = db.Chunks.AsNoTracking().Where(c => scopedDocuments.Any(doc => doc.Id == c.DocumentId));
        if (scope.Filter?.Page is int page) chunks = chunks.Where(chunk => chunk.PageNumber == page);
        if (scope.NodeIds is not { } selected) return chunks;

        return chunks.Where(chunk =>
            (chunk.Node != null && db.Nodes.Any(root => root.DocumentId == chunk.DocumentId && selected.Contains(root.Id)
                && chunk.Node.Path.IsDescendantOf(root.Path)))
            || (chunk.NodeId == null && selected.Contains(chunk.DocumentId)
                && !db.Nodes.Any(node => node.DocumentId == chunk.DocumentId)));
    }

    private static async Task<IReadOnlyList<DocumentChunk>> LoadTreeChunksAsync(
        IQueryable<DocumentChunkEntity> query, CancellationToken ct)
        => (await query.AsNoTracking().OrderBy(chunk => chunk.ChunkIndex).ToListAsync(ct)).Select(ToDomainChunk).ToArray();

    private static DocumentChunk ToDomainChunk(DocumentChunkEntity chunk) => new()
    {
        Id = chunk.Id,
        DocumentId = chunk.DocumentId,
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
        RowVersion = chunk.RowVersion,
        Embedding = chunk.Embedding?.ToArray()
    };

    private static RetrievalResult ToEvidence(DocumentChunkEntity chunk)
        => DocumentTreeContext.AsEvidence(chunk.Document!, ToDomainChunk(chunk));

    private async Task InvalidateSummariesAsync(KnowledgeDocument doc, IReadOnlyList<Guid?> changedNodes, CancellationToken ct)
    {
        if (changedNodes.All(id => id is null)) return;
        var stored = await db.Nodes.Where(node => node.DocumentId == doc.Id).ToListAsync(ct);
        var affected = DocumentTreeContext.AncestorIds(stored.Select(node => node.ToDomain()), changedNodes);
        if (affected.Count == 0) return;
        foreach (var node in stored.Where(node => affected.Contains(node.Id)))
        {
            node.SummaryText = null;
            node.SummaryEmbedding = null;
        }
        doc.TreeRevision++;
        doc.SummaryPending = true;
    }
}
