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
                && (EF.Functions.ILike(doc.FileName, "%.xlsx") || EF.Functions.ILike(doc.FileName, "%.csv")))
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

public sealed partial class InMemoryDocumentStore
{
    public Task<SheetPreview?> ReadSheetPreviewAsync(Guid documentId, string? sheet, int firstRow, int rowLimit,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (state.TreeLock)
        {
            if (!_documents.TryGetValue(documentId, out var document) || document.TenantId != CurrentTenantId)
                return Task.FromResult<SheetPreview?>(null);
            var profile = document.Sheets.Where(item => sheet is null || item.Name == sheet)
                .OrderBy(item => item.Name, StringComparer.Ordinal).FirstOrDefault();
            if (profile is null) return Task.FromResult<SheetPreview?>(null);
            var rows = profile.Rows.Where(row => row.RowNumber >= firstRow).OrderBy(row => row.RowNumber)
                .Take(rowLimit + 1).ToArray();
            return Task.FromResult<SheetPreview?>(SheetPreview.Create(profile, rows, rowLimit));
        }
    }

    public Task<TableSelection> ReadTablesAsync(RetrievalScope scope, int rowBudget, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (state.TreeLock)
        {
            var documents = _documents.Values.Where(doc => doc.TenantId == CurrentTenantId && scope.Allows(doc)
                && SpreadsheetProfiles.IsSpreadsheet(doc.FileName))
                .Select(doc => (Doc: doc, Chunks: ScopedChunks(doc, scope.NodeIds).ToArray()))
                .Where(item => item.Chunks.Length > 0).ToArray();
            var tables = new List<TableSheetEvidence>();
            foreach (var (doc, chunks) in documents)
            {
                var evidence = chunks.Select(chunk => DocumentTreeContext.AsEvidence(doc, chunk)).ToLookup(hit => hit.SourceMeta?.Sheet);
                var nodes = chunks.Select(chunk => chunk.NodeId).ToHashSet();
                foreach (var sheet in doc.Sheets.Where(sheet => evidence.Contains(sheet.Name)))
                {
                    var rows = sheet.Rows.Where(row => nodes.Contains(row.NodeId)).Take(rowBudget + 1).ToArray();
                    if (rows.Length > rowBudget) return Task.FromResult(new TableSelection(true, true, []));
                    rowBudget -= rows.Length;
                    tables.Add(new TableSheetEvidence(sheet, doc.FileName, rows, evidence[sheet.Name].ToArray()));
                }
            }
            return Task.FromResult(new TableSelection(documents.Length > 0, false, tables));
        }
    }
}
