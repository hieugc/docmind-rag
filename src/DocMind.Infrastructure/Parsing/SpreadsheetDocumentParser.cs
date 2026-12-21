using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Parsing;

/// <summary>
/// Parses .xlsx and .csv tabular files into Markdown tables, repeating the header row
/// in every row-batch segment so each RAG chunk remains self-contained.
/// </summary>
public sealed class SpreadsheetDocumentParser(IOptions<IngestionOptions>? options = null) : IDocumentParser
{
    private const int RowsPerBatch = 20;
    private const string XlsxMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public bool CanParse(string fileName, string contentType)
    {
        var ext = Path.GetExtension(fileName);
        return ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".csv", StringComparison.OrdinalIgnoreCase)
            || contentType.Equals(XlsxMime, StringComparison.OrdinalIgnoreCase)
            || contentType.Equals("text/csv", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(
        Stream content,
        string fileName,
        CancellationToken ct = default)
    {
        var ext = Path.GetExtension(fileName);
        if (ext.Equals(".csv", StringComparison.OrdinalIgnoreCase))
        {
            return await ParseCsvAsync(content, fileName, ct);
        }

        using var package = await OpenXmlPackageGuard.OpenAsync(content, options?.Value ?? new IngestionOptions(), ct);
        return ParseXlsx(package.Stream, ct);
    }

    private static async Task<IReadOnlyList<ParsedSegment>> ParseCsvAsync(
        Stream content,
        string fileName,
        CancellationToken ct)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var raw = await reader.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(raw)) return [];

        var rows = new List<(int RowNumber, IReadOnlyList<string> Cells)>();
        var rowNumber = 0;
        foreach (var line in raw.Replace("\r\n", "\n").Split('\n'))
        {
            rowNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            rows.Add((rowNumber, ParseCsvLine(line)));
        }

        return BuildTableSegments(Path.GetFileNameWithoutExtension(fileName), rows);
    }

    private static IReadOnlyList<ParsedSegment> ParseXlsx(Stream content, CancellationToken ct)
    {
        using var spreadsheet = SpreadsheetDocument.Open(content, isEditable: false);
        var workbookPart = spreadsheet.WorkbookPart;
        var sheets = workbookPart?.Workbook?.Sheets;
        if (workbookPart is null || sheets is null) return [];

        var sharedStrings = workbookPart.SharedStringTablePart?.SharedStringTable?
            .Elements<SharedStringItem>()
            .Select(s => s.InnerText)
            .ToArray() ?? [];

        var segments = new List<ParsedSegment>();

        foreach (var sheet in sheets.Elements<Sheet>())
        {
            ct.ThrowIfCancellationRequested();
            if (sheet.Id?.Value is null) continue;
            if (workbookPart.GetPartById(sheet.Id.Value) is not WorksheetPart wsPart) continue;

            var sheetName = sheet.Name?.Value ?? "Sheet";
            var sheetData = wsPart.Worksheet?.Elements<SheetData>().FirstOrDefault();
            if (sheetData is null) continue;

            var rows = new List<(int RowNumber, IReadOnlyList<string> Cells)>();
            var rowNumber = 0;
            foreach (var row in sheetData.Elements<Row>())
            {
                rowNumber = row.RowIndex is { Value: var index } ? checked((int)index) : rowNumber + 1;
                var rowValues = new List<string>();
                foreach (var cell in row.Elements<Cell>())
                {
                    var colIdx = GetColumnIndex(cell.CellReference?.Value);
                    while (rowValues.Count < colIdx) rowValues.Add(string.Empty);
                    rowValues.Add(ReadCellText(cell, sharedStrings));
                }

                if (rowValues.Any(v => !string.IsNullOrWhiteSpace(v)))
                {
                    rows.Add((rowNumber, rowValues));
                }
            }

            segments.AddRange(BuildTableSegments(sheetName, rows));
        }

        return segments;
    }

    internal static IReadOnlyList<ParsedSegment> BuildTableSegments(
        string sheetName,
        IReadOnlyList<(int RowNumber, IReadOnlyList<string> Cells)> rows)
    {
        if (rows.Count == 0) return [];

        var header = rows[0].Cells;
        var colCount = Math.Max(header.Count, rows.Max(r => r.Cells.Count));
        var normalizedHeader = NormalizeRow(header, colCount);

        if (rows.Count == 1)
        {
            return [new ParsedSegment(FormatMarkdownTable(normalizedHeader, []), PageNumber: null, SectionTitle: $"Sheet: {sheetName}",
                SourceMeta: new DocumentSourceMeta(Sheet: sheetName, RowStart: rows[0].RowNumber, RowEnd: rows[0].RowNumber))];
        }

        var segments = new List<ParsedSegment>();
        var dataRows = rows.Skip(1).ToList();

        for (var offset = 0; offset < dataRows.Count; offset += RowsPerBatch)
        {
            var batch = dataRows.Skip(offset).Take(RowsPerBatch)
                .Select(r => NormalizeRow(r.Cells, colCount))
                .ToList();

            var startRow = dataRows[offset].RowNumber;
            var endRow = offset + batch.Count + 1;
            var section = $"Sheet: {sheetName} (Rows {startRow}-{endRow})";
            var md = $"### {section}\n\n{FormatMarkdownTable(normalizedHeader, batch)}";
            segments.Add(new ParsedSegment(md, PageNumber: null, SectionTitle: section,
                SourceMeta: new DocumentSourceMeta(Sheet: sheetName, RowStart: startRow, RowEnd: endRow)));
        }

        return segments;
    }

    private static string FormatMarkdownTable(IReadOnlyList<string> header, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"| {string.Join(" | ", header)} |");
        sb.AppendLine($"| {string.Join(" | ", header.Select(_ => "---"))} |");
        foreach (var row in rows)
        {
            sb.AppendLine($"| {string.Join(" | ", row)} |");
        }
        return sb.ToString().Trim();
    }

    private static string[] NormalizeRow(IReadOnlyList<string> row, int colCount)
    {
        var result = new string[colCount];
        for (var i = 0; i < colCount; i++)
        {
            var val = i < row.Count ? row[i] : string.Empty;
            result[i] = val.Replace('\n', ' ').Replace('|', '/').Trim();
        }
        return result;
    }

    private static string ReadCellText(Cell cell, string[] sharedStrings)
    {
        var value = cell.CellValue?.InnerText ?? cell.InnerText ?? string.Empty;
        if (cell.DataType?.Value == CellValues.SharedString &&
            int.TryParse(value, out var idx) &&
            idx >= 0 && idx < sharedStrings.Length)
        {
            return sharedStrings[idx];
        }

        return value;
    }

    private static int GetColumnIndex(string? cellReference)
    {
        if (string.IsNullOrWhiteSpace(cellReference)) return 0;
        var index = 0;
        foreach (var ch in cellReference)
        {
            if (!char.IsLetter(ch)) break;
            index = index * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }
        return Math.Max(0, index - 1);
    }

    private static IReadOnlyList<string> ParseCsvLine(string line)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == ',' && !inQuotes)
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        cells.Add(current.ToString().Trim());
        return cells;
    }
}
