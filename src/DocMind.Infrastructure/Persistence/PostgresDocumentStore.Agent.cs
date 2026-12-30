using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore : IAgentDocumentStore
{
    private IQueryable<KnowledgeDocument> FilterDocuments(IQueryable<KnowledgeDocument> docs, EvidenceFilter filter)
    {
        if (!string.IsNullOrWhiteSpace(filter.FileName))
        {
            var name = filter.FileName.Trim().Replace("!", "!!", StringComparison.Ordinal)
                .Replace("%", "!%", StringComparison.Ordinal).Replace("_", "!_", StringComparison.Ordinal);
            var stem = name + ".%";
            docs = docs.Where(d => EF.Functions.ILike(d.FileName, name, "!")
                || EF.Functions.ILike(d.FileName, stem, "!"));
        }
        if (filter.Year is int year)
        {
            var term = year.ToString(System.Globalization.CultureInfo.InvariantCulture);
            docs = docs.Where(d => d.FileName.Contains(term));
        }
        if (filter.Quarter is int quarter)
        {
            var q = $"q{quarter}";
            var vi = $"quý {quarter}";
            docs = docs.Where(d => d.FileName.ToLower().Contains(q) || d.FileName.ToLower().Contains(vi));
        }
        if (filter.Category is not null || filter.Tags?.Length > 0)
        {
            var json = DocumentSourceMeta.Serialize(new DocumentSourceMeta(Category: filter.Category, Tags: filter.Tags))!;
            docs = docs.Where(d => db.Nodes.Any(n => n.DocumentId == d.Id && n.NodeType == DocumentNodeType.Document
                && n.SourceMetaJson != null && EF.Functions.JsonContains(n.SourceMetaJson, json)));
        }
        return docs;
    }

    public async Task<IReadOnlyList<ScopedSource>> SourcesAsync(RetrievalScope scope, CancellationToken ct)
    {
        var chunks = ScopedChunks(scope);
        return await ScopedDocuments(scope).Where(d => chunks.Any(c => c.DocumentId == d.Id))
            .OrderBy(d => d.Id).Select(d => new ScopedSource(d.Id, d.FileName)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ScopedSource>> PlannerSourcesAsync(RetrievalScope scope, CancellationToken ct)
    {
        var chunks = ScopedChunks(scope);
        var wholeDocuments = scope.NodeIds is not { Count: > 0 } && scope.Filter?.Page is null;
        // Match DocumentTreeContext.IsTableNode in SQL without loading every legacy figure's JSON.
        var legacyTables = db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM document_nodes
            WHERE "TenantId" = {tenantContext.TenantId} AND "NodeType" = {(int)DocumentNodeType.Figure}
                AND lower("SourceMetaJson" ->> 'regionType') = 'table'
            """);
        var rows = await ScopedDocuments(scope).Where(d => chunks.Any(c => c.DocumentId == d.Id))
            .OrderBy(d => d.FileName).ThenBy(d => d.Id).Take(20)
            .Select(d => new
            {
                d.Id, d.FileName,
                Meta = db.Nodes.Where(n => n.DocumentId == d.Id && n.NodeType == DocumentNodeType.Document)
                    .Select(n => n.SourceMetaJson).FirstOrDefault(),
                HasTables = (wholeDocuments && db.Sheets.Any(s => s.DocumentId == d.Id))
                    || chunks.Any(c => c.DocumentId == d.Id && c.Node != null
                        && (c.Node.NodeType == DocumentNodeType.Table || legacyTables.Contains(c.Node.Id)))
            }).ToListAsync(ct);
        return rows.Select(row =>
        {
            var meta = DocumentSourceMeta.Deserialize(row.Meta);
            return new ScopedSource(row.Id, row.FileName, meta?.Category, meta?.Tags?.Take(8).ToArray(), row.HasTables);
        }).ToArray();
    }

    public async Task<IReadOnlyList<RetrievalResult>> OverviewAsync(RetrievalScope scope, CancellationToken ct)
    {
        var chunks = ScopedChunks(scope);
        var proofs = await chunks.GroupBy(c => c.DocumentId)
            .Select(group => group.OrderBy(c => c.ChunkIndex).First().Id).ToArrayAsync(ct);
        var rows = await chunks.Where(c => proofs.Contains(c.Id)).Include(c => c.Document)
            .OrderBy(c => c.Document!.FileName).ThenBy(c => c.DocumentId).ToListAsync(ct);
        var ids = rows.Select(c => c.DocumentId).ToArray();
        var nodes = db.Nodes.AsNoTracking().Where(n => ids.Contains(n.DocumentId) && n.SummaryText != null);
        // A whole-document summary could reveal content outside a selected subtree or page.
        if (scope.Filter?.Page is not null) return rows.Select(ToEvidence).ToArray();
        if (scope.NodeIds is { Count: > 0 } selected)
            nodes = nodes.Where(n => selected.Contains(n.Id));
        else nodes = nodes.Where(n => n.NodeType == DocumentNodeType.Document);
        var summaries = (await nodes.OrderBy(n => n.OrderIndex).Select(n => new { n.DocumentId, n.SummaryText })
            .ToListAsync(ct)).ToLookup(n => n.DocumentId, n => n.SummaryText);
        return rows.Select(row => ToEvidence(row) with
        {
            ContextExcerpt = summaries[row.DocumentId].FirstOrDefault()
        }).ToArray();
    }
}
