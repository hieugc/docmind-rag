using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore
{
    public async Task<SheetPreview?> ReadSheetPreviewAsync(Guid documentId, string? sheet, int firstRow, int rowLimit,
        CancellationToken ct = default)
    {
        // Enforce parent document visibility/ownership filter so sibling users in a shared TenantId cannot read private sheets.
        var canAccessDoc = await db.Documents.AsNoTracking()
            .AnyAsync(doc => doc.Id == documentId && doc.DeletedFromWorkspaceAtUtc == null, ct);
        if (!canAccessDoc) return null;

        var profile = await db.Sheets.AsNoTracking()
            .Where(item => item.DocumentId == documentId && (sheet == null || item.Name == sheet))
            .OrderBy(item => item.Name).FirstOrDefaultAsync(ct);
        if (profile is null) return null;
        var rows = await db.SheetRows.AsNoTracking().Where(row => row.SheetId == profile.Id && row.RowNumber >= firstRow)
            .OrderBy(row => row.RowNumber).Take(rowLimit + 1).ToListAsync(ct);
        return SheetPreview.Create(profile, rows, rowLimit);
    }

    public async Task<TableSelection> ReadTablesAsync(RetrievalScope scope, int rowBudget, CancellationToken ct = default)
    {
        var documents = ScopedDocuments(scope);
        var scoped = ScopedChunks(scope);
        var eligible = await documents.Where(doc => scoped.Any(chunk => chunk.DocumentId == doc.Id)
                && (EF.Functions.ILike(doc.FileName, "%.xlsx") || EF.Functions.ILike(doc.FileName, "%.csv")
                    || db.Sheets.Any(sheet => sheet.DocumentId == doc.Id)))
            .Select(doc => new { doc.Id, doc.FileName }).ToListAsync(ct);
        if (eligible.Count == 0) return new TableSelection(false, false, []);

        var docNames = eligible.ToDictionary(doc => doc.Id, doc => doc.FileName);
        var docIds = docNames.Keys.ToArray();
        var profiles = await db.Sheets.AsNoTracking().Where(sheet => docIds.Contains(sheet.DocumentId)).ToListAsync(ct);
        var profileIds = profiles.Select(sheet => sheet.Id).ToArray();
        var rows = await db.SheetRows.AsNoTracking()
            .Where(row => profileIds.Contains(row.SheetId) && scoped.Any(chunk => chunk.NodeId == row.NodeId))
            .OrderBy(row => row.SheetId).ThenBy(row => row.RowNumber).Take(rowBudget + 1).ToListAsync(ct);
        if (rows.Count > rowBudget) return new TableSelection(true, true, []);

        var chunks = await scoped.Where(chunk => docIds.Contains(chunk.DocumentId) && chunk.SourceMetaJson != null)
            .Include(chunk => chunk.Document).OrderBy(chunk => chunk.ChunkIndex).ToListAsync(ct);
        var evidence = chunks.Select(ToEvidence).ToLookup(hit => (hit.DocumentId, hit.SourceMeta?.Sheet));
        var bySheet = rows.ToLookup(row => row.SheetId);
        var sheets = profiles.Where(profile => evidence.Contains((profile.DocumentId, profile.Name)))
            .Select(profile => new TableSheetEvidence(profile, docNames[profile.DocumentId],
                bySheet[profile.Id].ToArray(), evidence[(profile.DocumentId, profile.Name)].ToArray())).ToArray();
        return new TableSelection(true, false, sheets);
    }
}
