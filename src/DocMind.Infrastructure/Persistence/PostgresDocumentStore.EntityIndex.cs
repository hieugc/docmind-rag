using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore
{
    public async Task<IReadOnlyList<EntityLookupHit>> LookupEntitiesAsync(
        EntityLookupQuery query,
        CancellationToken ct = default)
    {
        var limit = Math.Clamp(query.Limit, 1, 200);
        var normalizedKey = string.IsNullOrWhiteSpace(query.Key)
            ? null
            : DocumentEntityExtractor.NormalizeKey(query.EntityType ?? DocumentEntityType.Sku, query.Key);

        var activeDocs = db.Documents.AsNoTracking()
            .Where(d => d.IsActive && d.Status == DocumentStatus.Indexed && d.DeletedFromWorkspaceAtUtc == null);

        if (query.NotebookId is Guid nb)
            activeDocs = activeDocs.Where(d => d.NotebookId == nb);

        if (query.DocumentIds is { Count: > 0 } docIds)
            activeDocs = activeDocs.Where(d => docIds.Contains(d.Id));
        else if (query.SelectedNodeIds is not { Count: > 0 })
            activeDocs = activeDocs.Where(d => d.IsSelected);

        IQueryable<Guid>? allowedNodeIds = null;
        if (query.SelectedNodeIds is { Count: > 0 } selectedIds)
        {
            var selectedPaths = await db.Nodes.AsNoTracking()
                .Where(n => selectedIds.Contains(n.Id))
                .Select(n => n.Path)
                .ToArrayAsync(ct);
            if (selectedPaths.Length == 0)
                return [];

            allowedNodeIds = db.Nodes.AsNoTracking()
                .Where(n => selectedPaths.Any(p => n.Path.IsDescendantOf(p)))
                .Select(n => n.Id);
        }

        var links = db.EntityLinks.AsNoTracking();
        if (query.EntityType is DocumentEntityType entityType)
            links = links.Where(l => l.EntityType == entityType);
        if (normalizedKey is not null)
            links = links.Where(l => l.NormalizedKey == normalizedKey || l.NormalizedKey.Contains(normalizedKey));
        if (allowedNodeIds is not null)
            links = links.Where(l => l.NodeId != null && allowedNodeIds.Contains(l.NodeId.Value));

        var results = await (
            from link in links
            join doc in activeDocs on link.DocumentId equals doc.Id
            orderby doc.FileName, link.PageNumber, link.DisplayValue
            select new EntityLookupHit(
                link.Id,
                link.DocumentId,
                doc.Version,
                doc.FileName,
                link.ChunkId,
                link.NodeId,
                link.EntityType,
                link.NormalizedKey,
                link.DisplayValue,
                link.VendorHint,
                link.PageNumber,
                link.SectionPath)
        ).Take(limit).ToListAsync(ct);

        return results;
    }

    private async Task ResyncEntityLinksForDocumentAsync(
        KnowledgeDocument doc,
        IReadOnlyList<DocumentChunkEntity> allChunks,
        CancellationToken ct)
    {
        var snapshot = new KnowledgeDocument
        {
            Id = doc.Id,
            TenantId = doc.TenantId,
            NotebookId = doc.NotebookId,
            FileName = doc.FileName,
            ContentType = doc.ContentType,
            ContentHash = doc.ContentHash,
            Version = doc.Version,
            Chunks = allChunks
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
                .ToList()
        };

        var freshLinks = DocumentEntityExtractor.Extract(snapshot);
        await db.EntityLinks.Where(link => link.DocumentId == doc.Id).ExecuteDeleteAsync(ct);
        foreach (var link in freshLinks)
        {
            link.TenantId = doc.TenantId;
            link.NotebookId = doc.NotebookId;
            link.DocumentId = doc.Id;
        }
        if (freshLinks.Count > 0)
            db.EntityLinks.AddRange(freshLinks);
    }
}
