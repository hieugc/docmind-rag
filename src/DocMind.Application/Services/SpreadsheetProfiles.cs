using System.Globalization;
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
            var dotIsThousands = InferDotThousandsColumns(header, dataRows, width);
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
                    cells[col] = ParseCell(value, dotIsThousands[col]);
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
        => ParseCell(TextNormalizer.StripNul(value), dotIsThousands: false);

    private static SpreadsheetCell ParseCell(string value, bool dotIsThousands)
    {
        if (string.IsNullOrWhiteSpace(value)) return new SpreadsheetCell(null, null, null);
        var trimmed = value.Trim();
        return new SpreadsheetCell(trimmed,
            TryParseNumber(trimmed, out var number, dotIsThousands) ? number : null,
            bool.TryParse(trimmed, out var boolean) ? boolean : null);
    }

    private static bool[] InferDotThousandsColumns(ParsedTableRow header, IReadOnlyList<ParsedTableRow> dataRows, int width)
    {
        var currencyCols = new List<int>();
        for (var col = 0; col < Math.Min(width, header.Cells.Count); col++)
        {
            var h = header.Cells[col].Trim();
            if (h.Contains("currency", StringComparison.OrdinalIgnoreCase)
                || h.Contains("tiền", StringComparison.OrdinalIgnoreCase)
                || h.Contains("ccy", StringComparison.OrdinalIgnoreCase))
            {
                currencyCols.Add(col);
            }
        }

        var hasZeroDecimalCurrencyInSheet = dataRows.Any(row => currencyCols.Any(c =>
            c < row.Cells.Count && QuoteCurrencyConversion.NormalizeCurrency(row.Cells[c]) is "VND" or "JPY" or "KRW"));

        var result = new bool[width];
        for (var col = 0; col < width; col++)
        {
            var sawGroupedDot = false;
            var sawUsDecimal = false;
            var sawZeroDecimalRowCurrency = false;

            foreach (var row in dataRows)
            {
                if (col >= row.Cells.Count) continue;
                var raw = row.Cells[col].Trim();
                if (raw.Length == 0) continue;

                var hasVnd = false;
                var stripped = StripSignAndCurrency(raw.AsSpan(), out _, ref hasVnd).ToString();
                if (hasVnd || (hasZeroDecimalCurrencyInSheet && currencyCols.Any(c =>
                    c < row.Cells.Count && QuoteCurrencyConversion.NormalizeCurrency(row.Cells[c]) is "VND" or "JPY" or "KRW")))
                {
                    sawZeroDecimalRowCurrency = true;
                }

                if (stripped.Contains('.') && !stripped.Contains(',') && !stripped.Contains(' '))
                {
                    if (IsGroupedThousands(stripped, '.', out _))
                    {
                        if (stripped.Count(c => c == '.') >= 2)
                            sawGroupedDot = true;
                    }
                    else if (decimal.TryParse(stripped, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _))
                    {
                        sawUsDecimal = true;
                    }
                }
                else if (stripped.Contains(',') && stripped.Contains('.') && stripped.LastIndexOf('.') > stripped.LastIndexOf(','))
                {
                    sawUsDecimal = true;
                }
            }

            if (!sawUsDecimal && (sawGroupedDot || sawZeroDecimalRowCurrency))
                result[col] = true;
        }

        return result;
    }

    private static ReadOnlySpan<char> StripSignAndCurrency(ReadOnlySpan<char> span, out bool isNegative, ref bool hasVndCurrency)
    {
        isNegative = false;
        span = span.Trim();
        if (span.Length >= 3 && span[0] == '(' && span[^1] == ')')
        {
            isNegative = true;
            span = span[1..^1].Trim();
        }

        if (span.Length > 0 && span[0] == '-')
        {
            isNegative = !isNegative;
            span = span[1..].Trim();
        }
        else if (span.Length > 0 && span[0] == '+')
        {
            span = span[1..].Trim();
        }

        span = StripCurrencyOrPercent(span, ref hasVndCurrency);
        if (span.IsEmpty) return span;

        if (span[0] == '-')
        {
            isNegative = !isNegative;
            span = span[1..].Trim();
        }
        else if (span[0] == '+')
        {
            span = span[1..].Trim();
        }

        return span;
    }

    private static bool TryParseNumber(string trimmed, out decimal number, bool dotIsThousands = false)
    {
        number = 0;
        if (trimmed.Contains('/') || trimmed.Contains(':') || trimmed.Count(c => c == '-') > 1)
            return false;

        if (!dotIsThousands && decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            return true;

        var hasVndCurrency = false;
        var span = StripSignAndCurrency(trimmed.AsSpan(), out var isNegative, ref hasVndCurrency);
        if (span.IsEmpty)
        {
            number = 0;
            return false;
        }

        var text = span.ToString();
        var hasDigit = false;
        foreach (var ch in text)
        {
            if (char.IsDigit(ch)) { hasDigit = true; continue; }
            if (ch is '.' or ',' or ' ') continue;
            return false;
        }
        if (!hasDigit)
            return false;

        string normalized;
        var hasDot = text.Contains('.');
        var hasComma = text.Contains(',');
        var hasSpace = text.Contains(' ');

        if (hasSpace)
        {
            if (!IsGroupedThousands(text, ' ', out normalized))
                return false;
        }
        else if (hasDot && hasComma)
        {
            var lastDot = text.LastIndexOf('.');
            var lastComma = text.LastIndexOf(',');
            if (lastComma > lastDot)
            {
                // EU/VN format: 1.250.000,50
                var intPart = text[..lastComma];
                var fracPart = text[(lastComma + 1)..];
                if (!IsGroupedThousands(intPart, '.', out var cleanInt) || fracPart.Length == 0 || !fracPart.All(char.IsDigit))
                    return false;
                normalized = cleanInt + "." + fracPart;
            }
            else
            {
                // US format: 1,250,000.50
                var intPart = text[..lastDot];
                var fracPart = text[(lastDot + 1)..];
                if (!IsGroupedThousands(intPart, ',', out var cleanInt) || fracPart.Length == 0 || !fracPart.All(char.IsDigit))
                    return false;
                normalized = cleanInt + "." + fracPart;
            }
        }
        else if (hasComma)
        {
            if (IsGroupedThousands(text, ',', out normalized))
            {
                // e.g. 25,000,000 or 1,250
            }
            else if (text.Count(c => c == ',') == 1)
            {
                normalized = text.Replace(',', '.');
            }
            else
            {
                return false;
            }
        }
        else if (hasDot)
        {
            var dotCount = text.Count(c => c == '.');
            if (dotCount >= 2 || hasVndCurrency || (dotIsThousands && IsGroupedThousands(text, '.', out _)))
            {
                if (!IsGroupedThousands(text, '.', out normalized))
                    return false;
            }
            else
            {
                normalized = text;
            }
        }
        else
        {
            normalized = text;
        }

        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number))
            return false;

        if (isNegative)
            number = -number;
        return true;
    }

    private static ReadOnlySpan<char> StripCurrencyOrPercent(ReadOnlySpan<char> span, scoped ref bool hasVndCurrency)
    {
        span = span.Trim();
        if (span.EndsWith("%"))
            span = span[..^1].Trim();

        string[] prefixes = ["VNĐ", "VND", "USD", "EUR", "JPY", "GBP", "AUD", "CAD", "SGD", "CNY", "KRW", "THB", "US$", "CA$", "A$", "S$", "đồng", "dong", "$", "€", "£", "¥", "₫", "đ"];
        foreach (var p in prefixes)
        {
            if (span.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            {
                if (p is "VNĐ" or "VND" or "₫" or "đ" or "đồng" or "dong") hasVndCurrency = true;
                span = span[p.Length..].Trim();
                break;
            }
        }

        string[] suffixes = ["VNĐ", "VND", "USD", "EUR", "JPY", "GBP", "AUD", "CAD", "SGD", "CNY", "KRW", "THB", "US$", "CA$", "A$", "S$", "đồng", "dong", "₫", "đ", "$", "€", "£", "¥"];
        foreach (var s in suffixes)
        {
            if (span.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            {
                if (s is "VNĐ" or "VND" or "₫" or "đ" or "đồng" or "dong") hasVndCurrency = true;
                span = span[..^s.Length].Trim();
                break;
            }
        }

        return span;
    }

    private static bool IsGroupedThousands(string text, char separator, out string clean)
    {
        clean = string.Empty;
        var parts = text.Split(separator);
        if (parts.Length < 2) return false;
        if (parts[0].Length is < 1 or > 3 || !parts[0].All(char.IsDigit)) return false;
        for (var i = 1; i < parts.Length; i++)
        {
            if (parts[i].Length != 3 || !parts[i].All(char.IsDigit)) return false;
        }
        clean = string.Concat(parts);
        return true;
    }

    public static bool IsSpreadsheet(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() is ".csv" or ".xlsx";
}
