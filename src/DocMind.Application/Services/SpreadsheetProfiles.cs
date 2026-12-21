using System.Globalization;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public static class SpreadsheetProfiles
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<SpreadsheetSheet> Create(KnowledgeDocument document, IReadOnlyList<ParsedSheet> sheets,
        IReadOnlyList<DocumentChunk>? evidence = null)
    {
        var chunks = (evidence ?? document.Chunks).Where(chunk => chunk.NodeId.HasValue)
            .DistinctBy(chunk => chunk.NodeId)
            .Select(chunk => (Node: chunk.NodeId!.Value, Source: DocumentSourceMeta.Deserialize(chunk.SourceMetaJson)))
            .Where(info => info.Source?.Sheet is not null)
            .ToLookup(info => info.Source!.Sheet!, StringComparer.Ordinal);

        var profiles = new List<SpreadsheetSheet>();
        foreach (var sheet in sheets.Where(sheet => sheet.Rows.Count > 0))
        {
            var header = sheet.Rows[0];
            var width = sheet.Rows.Max(row => row.Cells.Count);
            if (width > 16_384) throw new InvalidDataException("Spreadsheet exceeds the column limit.");

            var columns = new SpreadsheetValueType[width];
            var batches = chunks[sheet.Name].OrderBy(info => info.Source!.RowStart).ToArray();
            var sheetId = Guid.NewGuid();
            var rows = new List<SpreadsheetRow>();
            var batch = 0;
            foreach (var row in sheet.Rows.Skip(1))
            {
                while (batch < batches.Length && row.RowNumber > batches[batch].Source!.RowEnd) batch++;
                if (batch == batches.Length || row.RowNumber < batches[batch].Source!.RowStart)
                    throw new InvalidDataException("Spreadsheet row has no source range.");

                var cells = new SpreadsheetCell[width];
                for (var col = 0; col < width; col++)
                {
                    var value = col < row.Cells.Count ? row.Cells[col] : string.Empty;
                    cells[col] = ParseCell(value);
                    var type = cells[col] switch
                    {
                        { Number: not null } => SpreadsheetValueType.Number,
                        { Boolean: not null } => SpreadsheetValueType.Boolean,
                        { Text: not null } => SpreadsheetValueType.Text,
                        _ => SpreadsheetValueType.Empty
                    };
                    if (type == SpreadsheetValueType.Empty || columns[col] == type) continue;
                    columns[col] = columns[col] == SpreadsheetValueType.Empty ? type : SpreadsheetValueType.Mixed;
                }

                rows.Add(new SpreadsheetRow
                {
                    SheetId = sheetId,
                    RowNumber = row.RowNumber,
                    NodeId = batches[batch].Node,
                    CellsJson = JsonSerializer.Serialize(cells, JsonOptions)
                });
            }

            var schema = Enumerable.Range(0, width).Select(col =>
            {
                var name = col < header.Cells.Count ? header.Cells[col].Trim() : "";
                return new SpreadsheetColumn($"c{col + 1}", name.Length == 0 ? $"Column {col + 1}" : name, columns[col]);
            });
            profiles.Add(new SpreadsheetSheet
            {
                Id = sheetId, TenantId = document.TenantId, NotebookId = document.NotebookId, DocumentId = document.Id,
                Name = sheet.Name, HeaderRow = header.RowNumber,
                ColumnsJson = JsonSerializer.Serialize(schema, JsonOptions), Rows = rows
            });
        }
        return profiles;
    }

    public static SpreadsheetColumn[] ReadColumns(SpreadsheetSheet sheet)
        => JsonSerializer.Deserialize<SpreadsheetColumn[]>(sheet.ColumnsJson, JsonOptions) ?? [];

    public static SpreadsheetCell[] ReadCells(SpreadsheetRow row)
        => JsonSerializer.Deserialize<SpreadsheetCell[]>(row.CellsJson, JsonOptions) ?? [];

    public static SpreadsheetCell ParseCell(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return new SpreadsheetCell(null, null, null);
        return new SpreadsheetCell(value.Trim(),
            decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null,
            bool.TryParse(value, out var boolean) ? boolean : null);
    }

    public static bool IsSpreadsheet(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() is ".csv" or ".xlsx";
}
