using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pgvector;

namespace DocMind.Infrastructure.Persistence;

internal sealed class InPlaceReembedService(
    IServiceScopeFactory scopeFactory,
    IEmbeddingTargetResolver embeddingTargetResolver,
    ISystemSettingsProvider settingsProvider,
    ILogger<InPlaceReembedService>? logger = null) : IReembedService
{
    public async Task<ReembedBatchResult> ReembedPendingAsync(int maxDocuments = 10, CancellationToken ct = default)
    {
        var limit = Math.Clamp(maxDocuments, 1, 50);
        var pinned = await embeddingTargetResolver.PinAsync(ct);
        var targetSig = pinned.Signature;

        List<(Guid Id, Guid TenantId, string FileName)> candidates;
        await using (var scanScope = scopeFactory.CreateAsyncScope())
        {
            var scanDb = scanScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var rows = await scanDb.Documents.IgnoreQueryFilters().AsNoTracking()
                .Where(d => d.IsActive && d.DeletedFromWorkspaceAtUtc == null
                    && d.Status == DocumentStatus.Indexed
                    && (d.EmbeddingSignature == null || d.EmbeddingSignature != targetSig))
                .OrderBy(d => d.CreatedAtUtc).ThenBy(d => d.Id)
                .Take(limit)
                .Select(d => new { d.Id, d.TenantId, d.FileName })
                .ToListAsync(ct);
            candidates = rows.Select(r => (r.Id, r.TenantId, r.FileName)).ToList();
        }

        var updated = 0;
        var skipped = 0;
        var failed = 0;
        var errors = new List<string>();

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var outcome = await ReembedDocumentAsync(candidate.Id, candidate.TenantId, pinned, ct);
                if (outcome == DocumentReembedOutcome.Updated) updated++;
                else skipped++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed++;
                errors.Add($"{candidate.FileName}: {ex.Message}");
                logger?.LogWarning(ex, "In-place re-embedding failed for document {DocumentId}.", candidate.Id);
            }
        }

        settingsProvider.Invalidate();

        int remaining;
        await using (var countScope = scopeFactory.CreateAsyncScope())
        {
            var countDb = countScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            remaining = await countDb.Documents.IgnoreQueryFilters().AsNoTracking()
                .CountAsync(d => d.IsActive && d.DeletedFromWorkspaceAtUtc == null
                    && d.Status == DocumentStatus.Indexed
                    && (d.EmbeddingSignature == null || d.EmbeddingSignature != targetSig), ct);
        }

        return new ReembedBatchResult(
            targetSig,
            candidates.Count,
            updated,
            skipped,
            failed,
            remaining,
            errors);
    }

    private enum DocumentReembedOutcome
    {
        Updated,
        Skipped
    }

    private async Task<DocumentReembedOutcome> ReembedDocumentAsync(
        Guid documentId,
        Guid tenantId,
        PinnedEmbeddingTarget pinned,
        CancellationToken ct)
    {
        using var _ = OcrIngestionScope.Begin(tenantId, accountId: null);
        await using var scope = scopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        sp.GetRequiredService<MutableTenantContext>().Set(tenantId, null, "System", true);
        var db = sp.GetRequiredService<DocMindDbContext>();

        var doc = await db.Documents.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == documentId && d.IsActive && d.DeletedFromWorkspaceAtUtc == null
                && d.Status == DocumentStatus.Indexed, ct);
        if (doc is null || string.Equals(doc.EmbeddingSignature, pinned.Signature, StringComparison.Ordinal))
            return DocumentReembedOutcome.Skipped;

        var snapshotRevision = doc.TreeRevision;
        var chunks = await db.Chunks.AsNoTracking()
            .Where(c => c.DocumentId == documentId)
            .OrderBy(c => c.ChunkIndex)
            .ToListAsync(ct);
        var nodes = await db.Nodes.AsNoTracking()
            .Where(n => n.DocumentId == documentId)
            .OrderBy(n => n.OrderIndex)
            .ToListAsync(ct);

        var rootNode = nodes.FirstOrDefault(n => n.NodeType == DocumentNodeType.Document);
        var rootMeta = DocumentSourceMeta.Deserialize(rootNode?.SourceMetaJson);

        var chunkVectors = Array.Empty<float[]>();
        if (chunks.Count > 0)
        {
            var chunkInputs = new string[chunks.Count];
            for (var i = 0; i < chunks.Count; i++)
            {
                var c = chunks[i];
                chunkInputs[i] = pinned.Policy.ContextualPrefix
                    ? new EmbeddingContext(doc.FileName, c.PageNumber, c.SectionTitle, rootMeta?.Category, rootMeta?.Tags)
                        .Prefix(c.Content)
                    : c.Content;
            }
            chunkVectors = await EmbeddingBatchExecutor.GenerateInBatchesAsync(pinned.Generator, chunkInputs, pinned.Policy, ct);
        }

        var nodesWithSummary = nodes.Where(n => !string.IsNullOrWhiteSpace(n.SummaryText)).ToList();
        var summaryVectors = Array.Empty<float[]>();
        if (nodesWithSummary.Count > 0)
        {
            var summaryInputs = new string[nodesWithSummary.Count];
            for (var i = 0; i < nodesWithSummary.Count; i++)
            {
                var n = nodesWithSummary[i];
                summaryInputs[i] = n.NodeType == DocumentNodeType.Document
                    ? DocumentTreeSummaryService.BuildSummaryEmbeddingText(n.SummaryText!, rootMeta?.Category, rootMeta?.Tags)
                    : n.SummaryText!;
            }
            summaryVectors = await EmbeddingBatchExecutor.GenerateInBatchesAsync(pinned.Generator, summaryInputs, pinned.Policy, ct);
        }

        // Abort commit cleanly if active embedding settings changed while vectors were being generated.
        var currentActiveSig = await settingsProvider.GetActiveEmbeddingSignatureAsync(ct);
        if (!string.Equals(currentActiveSig, pinned.Signature, StringComparison.Ordinal))
            return DocumentReembedOutcome.Skipped;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var claimed = await db.Documents
            .Where(d => d.Id == documentId
                && d.TenantId == tenantId
                && d.TreeRevision == snapshotRevision
                && d.IsActive
                && d.DeletedFromWorkspaceAtUtc == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.EmbeddingSignature, pinned.Signature)
                .SetProperty(d => d.TreeRevision, snapshotRevision + 1), ct);
        if (claimed != 1)
        {
            await tx.RollbackAsync(ct);
            return DocumentReembedOutcome.Skipped;
        }

        if (chunks.Count > 0)
        {
            var chunkMap = new Dictionary<Guid, Vector>(chunks.Count);
            for (var i = 0; i < chunks.Count; i++)
                chunkMap[chunks[i].Id] = new Vector(chunkVectors[i]);

            var trackedChunks = await db.Chunks
                .Where(c => c.DocumentId == documentId)
                .ToListAsync(ct);
            foreach (var entity in trackedChunks)
            {
                if (chunkMap.TryGetValue(entity.Id, out var vec))
                    entity.Embedding = vec;
            }
        }

        if (nodesWithSummary.Count > 0)
        {
            var summaryMap = new Dictionary<Guid, Vector>(nodesWithSummary.Count);
            for (var i = 0; i < nodesWithSummary.Count; i++)
                summaryMap[nodesWithSummary[i].Id] = new Vector(summaryVectors[i]);

            var trackedNodes = await db.Nodes
                .Where(n => n.DocumentId == documentId)
                .ToListAsync(ct);
            foreach (var entity in trackedNodes)
            {
                if (summaryMap.TryGetValue(entity.Id, out var vec))
                    entity.SummaryEmbedding = vec;
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return DocumentReembedOutcome.Updated;
    }
}
