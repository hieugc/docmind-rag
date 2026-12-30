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
public sealed class SpreadsheetDocumentParser(IOptions<IngestionOptions>? options = null) : ISpreadsheetParser
{
    private const int RowsPerBatch = 20;
    private const string XlsxMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const int MaxSpreadsheetRows = 25_000;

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
        return (await ParseSpreadsheetAsync(content, fileName, ct)).Segments;
    }

    public async Task<ParsedSpreadsheet> ParseSpreadsheetAsync(
        Stream content, string fileName, CancellationToken ct = default)
    {
        IReadOnlyList<ParsedSheet> sheets;
        if (Path.GetExtension(fileName).Equals(".csv", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            var text = await reader.ReadToEndAsync(ct);
            sheets = [new ParsedSheet(Path.GetFileNameWithoutExtension(fileName), ParseCsvRows(text, ct))];
        }
        else
        {
            using var package = await OpenXmlPackageGuard.OpenAsync(content, options?.Value ?? new IngestionOptions(), ct);
            sheets = ParseXlsx(package.Stream, ct);
        }
        var segments = sheets.SelectMany(sheet => BuildTableSegments(sheet.Name, sheet.Rows)).ToArray();
        return new ParsedSpreadsheet(segments, sheets);
    }

    private static IReadOnlyList<ParsedSheet> ParseXlsx(Stream content, CancellationToken ct)
    {
        using var spreadsheet = SpreadsheetDocument.Open(content, isEditable: false);
        var workbookPart = spreadsheet.WorkbookPart;
        var sheets = workbookPart?.Workbook?.Sheets;
        if (workbookPart is null || sheets is null) return [];

        var styleFonts = BuildWorkbookStyleFonts(workbookPart);
        var sharedStrings = workbookPart.SharedStringTablePart?.SharedStringTable?
            .Elements<SharedStringItem>()
            .ToArray() ?? [];

        var parsedSheets = new List<ParsedSheet>();

        foreach (var sheet in sheets.Elements<Sheet>())
        {
            ct.ThrowIfCancellationRequested();
            if (sheet.Id?.Value is null) continue;
            if (workbookPart.GetPartById(sheet.Id.Value) is not WorksheetPart wsPart) continue;

            var sheetName = sheet.Name?.Value ?? "Sheet";
            var sheetData = wsPart.Worksheet?.Elements<SheetData>().FirstOrDefault();
            if (sheetData is null) continue;

            var rows = new List<ParsedTableRow>();
            var rowNumber = 0;
            foreach (var row in sheetData.Elements<Row>())
            {
                if (rows.Count >= MaxSpreadsheetRows)
                    throw new InvalidDataException($"Spreadsheet exceeds the maximum row limit ({MaxSpreadsheetRows}).");
                var index = row.RowIndex is { Value: var savedIndex } ? checked((int)savedIndex) : rowNumber + 1;
                if (index <= rowNumber || index > 1_048_576)
                    throw new InvalidDataException("The worksheet has invalid source row indices.");
                rowNumber = index;
                var rowValues = new List<string>();
                foreach (var cell in row.Elements<Cell>())
                {
                    var colIdx = cell.CellReference?.Value is { } reference ? GetColumnIndex(reference) : rowValues.Count;
                    if (colIdx < rowValues.Count || colIdx >= 16_384)
                        throw new InvalidDataException("The worksheet has invalid source column indices.");
                    while (rowValues.Count < colIdx) rowValues.Add(string.Empty);
                    rowValues.Add(ReadCellText(cell, sharedStrings, styleFonts));
                }

                if (rowValues.Any(v => !string.IsNullOrWhiteSpace(v)))
                {
                    rows.Add(new ParsedTableRow(rowNumber, rowValues));
                }
            }

            parsedSheets.Add(new ParsedSheet(sheetName, rows));
        }

        return parsedSheets;
    }

    internal static IReadOnlyList<ParsedSegment> BuildTableSegments(
        string sheetName,
        IReadOnlyList<ParsedTableRow> rows)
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
            var endRow = dataRows[offset + batch.Count - 1].RowNumber;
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

    private static LegacyVietnameseFont[] BuildWorkbookStyleFonts(WorkbookPart workbookPart)
    {
        var stylesheet = workbookPart.WorkbookStylesPart?.Stylesheet;
        if (stylesheet is null) return [];

        var fontNames = stylesheet.Fonts?.Elements<Font>()
            .Select(f => f.FontName?.Val?.Value)
            .ToArray() ?? [];
        var cellFormats = stylesheet.CellFormats?.Elements<CellFormat>().ToArray() ?? [];
        var result = new LegacyVietnameseFont[cellFormats.Length];
        for (var i = 0; i < cellFormats.Length; i++)
        {
            var fontId = cellFormats[i].FontId?.Value;
            if (fontId.HasValue && fontId.Value < (uint)fontNames.Length)
                result[i] = LegacyVietnameseEncoding.DetectFont(fontNames[(int)fontId.Value]);
        }
        return result;
    }

    private static string ReadCellText(Cell cell, SharedStringItem[] sharedStrings, LegacyVietnameseFont[] styleFonts)
    {
        var cellFont = cell.StyleIndex is { Value: var styleIdx } && styleIdx < (uint)styleFonts.Length
            ? styleFonts[(int)styleIdx]
            : LegacyVietnameseFont.None;

        var value = cell.CellValue?.InnerText ?? string.Empty;
        if (cell.DataType?.Value == CellValues.Boolean)
            return value switch { "1" => "true", "0" => "false", _ => string.Empty };
        if (cell.DataType?.Value == CellValues.SharedString &&
            int.TryParse(value, out var idx) &&
            idx >= 0 && idx < sharedStrings.Length)
        {
            var item = sharedStrings[idx];
            var runs = item.Elements<Run>().ToList();
            if (runs.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (var run in runs)
                {
                    var runFontName = run.RunProperties?.Elements<RunFont>().FirstOrDefault()?.Val?.Value;
                    var effectiveFont = !string.IsNullOrWhiteSpace(runFontName)
                        ? LegacyVietnameseEncoding.DetectFont(runFontName)
                        : cellFont;
                    var runText = run.Text?.Text ?? string.Empty;
                    sb.Append(effectiveFont == LegacyVietnameseFont.None
                        ? runText
                        : LegacyVietnameseEncoding.ConvertToUnicode(runText, effectiveFont));
                }
                return sb.ToString();
            }
            var plain = item.InnerText;
            return cellFont == LegacyVietnameseFont.None
                ? plain
                : LegacyVietnameseEncoding.ConvertToUnicode(plain, cellFont);
        }

        if (cell.InlineString is not null)
        {
            var inline = cell.InlineString.InnerText;
            return cellFont == LegacyVietnameseFont.None
                ? inline
                : LegacyVietnameseEncoding.ConvertToUnicode(inline, cellFont);
        }

        return cellFont == LegacyVietnameseFont.None || cell.DataType?.Value != CellValues.String
            ? value
            : LegacyVietnameseEncoding.ConvertToUnicode(value, cellFont);
    }

    private static int GetColumnIndex(string? cellReference)
    {
        if (string.IsNullOrWhiteSpace(cellReference)) return 0;
        var index = 0;
        foreach (var ch in cellReference)
        {
            if (!char.IsLetter(ch)) break;
            if (!char.IsAsciiLetter(ch) || index > 16384) return -1;
            index = index * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }
        return Math.Max(0, index - 1);
    }

    private static IReadOnlyList<ParsedTableRow> ParseCsvRows(string text, CancellationToken ct)
    {
        var rows = new List<ParsedTableRow>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var rowNumber = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (i % 4096 == 0) ct.ThrowIfCancellationRequested();
            var ch = text[i];
            if (ch == '"' && (inQuotes || field.Length == 0))
            {
                if (inQuotes && i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == ',' && !inQuotes)
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else if (ch is '\r' or '\n' && !inQuotes)
            {
                FinishRow();
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            }
            else
            {
                field.Append(ch);
            }
        }
        if (inQuotes) throw new InvalidDataException("CSV ends inside an open quoted field.");
        if (field.Length > 0 || fields.Count > 0) FinishRow();
        return rows;

        void FinishRow()
        {
            rowNumber++;
            fields.Add(field.ToString());
            if (fields.Any(value => !string.IsNullOrWhiteSpace(value)))
            {
                if (rows.Count >= MaxSpreadsheetRows)
                    throw new InvalidDataException($"Spreadsheet exceeds the supported limit of {MaxSpreadsheetRows} rows.");
                rows.Add(new ParsedTableRow(rowNumber, fields.ToArray()));
            }
            field.Clear();
            fields.Clear();
        }
    }
}
