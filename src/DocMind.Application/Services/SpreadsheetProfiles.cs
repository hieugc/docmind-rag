using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public static class SpreadsheetProfiles
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static DocumentSourceMeta? CleanSheetMetadata(DocumentSourceMeta? meta)
        => meta?.Sheet is { } name && name.Contains('\0')
            ? meta with { Sheet = TextNormalizer.StripNul(name) } : meta;

    private static ParsedTableRow CleanRow(ParsedTableRow row)
        => row.Cells.Any(cell => cell.Contains('\0'))
            ? row with { Cells = row.Cells.Select(TextNormalizer.StripNul).ToArray() } : row;

    public static IReadOnlyList<SpreadsheetSheet> Create(KnowledgeDocument document, IReadOnlyList<ParsedSheet> sheets,
        IReadOnlyList<DocumentChunk>? evidence = null)
    {
        var chunks = (evidence ?? document.Chunks).Where(chunk => chunk.NodeId.HasValue)
            .Select(chunk => (Node: chunk.NodeId!.Value, Source: CleanSheetMetadata(DocumentSourceMeta.Deserialize(chunk.SourceMetaJson))))
            .Where(info => info.Source?.Sheet is not null)
            .DistinctBy(info => (info.Node, info.Source!.Sheet!, info.Source.RowStart, info.Source.RowEnd))
            .ToLookup(info => info.Source!.Sheet!, StringComparer.Ordinal);

        var profiles = new List<SpreadsheetSheet>();
        foreach (var sheet in sheets.Where(sheet => sheet.Rows.Count > 0))
        {
            var sheetName = TextNormalizer.StripNul(sheet.Name);
            var header = CleanRow(sheet.Rows[0]);
            var width = sheet.Rows.Max(row => row.Cells.Count);
            if (width > 16_384) throw new InvalidDataException("Spreadsheet exceeds the column limit.");

            var dataRows = sheet.Rows.Skip(1).Select(CleanRow).ToList();
            var dotIsThousands = SpreadsheetValueParser.InferDotThousandsColumns(header, dataRows, width);
            var columns = new SpreadsheetValueType[width];
            var batches = chunks[sheetName].OrderBy(info => info.Source!.RowStart).ToArray();
            var sheetId = Guid.NewGuid();
            var rows = new List<SpreadsheetRow>();
            var batch = 0;
            foreach (var row in dataRows)
            {
                while (batch < batches.Length && row.RowNumber > batches[batch].Source!.RowEnd) batch++;
                if (batch == batches.Length || row.RowNumber < batches[batch].Source!.RowStart)
                    throw new InvalidDataException("Spreadsheet row has no source range.");

                var cells = new SpreadsheetCell[width];
                for (var col = 0; col < width; col++)
                {
                    var value = col < row.Cells.Count ? row.Cells[col] : string.Empty;
                    cells[col] = SpreadsheetValueParser.ParseCell(value, dotIsThousands[col]);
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
                    TenantId = document.TenantId,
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
                Name = sheetName, HeaderRow = header.RowNumber,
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
        => SpreadsheetValueParser.ParseCell(TextNormalizer.StripNul(value), dotIsThousands: false);

    public static bool IsSpreadsheet(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() is ".csv" or ".xlsx";
}
