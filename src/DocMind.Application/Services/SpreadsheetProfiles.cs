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
        var trimmed = value.Trim();
        return new SpreadsheetCell(trimmed,
            TryParseNumber(trimmed, out var number) ? number : null,
            bool.TryParse(trimmed, out var boolean) ? boolean : null);
    }

    private static bool TryParseNumber(string trimmed, out decimal number)
    {
        if (decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            return true;

        if (trimmed.Contains('/') || trimmed.Contains(':') || trimmed.Count(c => c == '-') > 1)
            return false;

        var span = trimmed.AsSpan();
        var isNegative = false;
        if (span.Length >= 3 && span[0] == '(' && span[^1] == ')')
        {
            isNegative = true;
            span = span[1..^1].Trim();
        }

        var hasVndCurrency = false;
        span = StripCurrencyOrPercent(span, ref hasVndCurrency);
        if (span.IsEmpty)
            return false;

        if (span[0] == '-')
        {
            isNegative = !isNegative;
            span = span[1..].Trim();
        }
        else if (span[0] == '+')
        {
            span = span[1..].Trim();
        }

        if (span.IsEmpty)
            return false;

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
            if (dotCount >= 2 || hasVndCurrency)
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

        string[] prefixes = ["USD", "VND", "EUR", "JPY", "GBP", "AUD", "CAD", "SGD", "CNY", "KRW", "THB", "$", "€", "£", "¥", "₫", "đ"];
        foreach (var p in prefixes)
        {
            if (span.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            {
                if (p is "VND" or "₫" or "đ") hasVndCurrency = true;
                span = span[p.Length..].Trim();
                break;
            }
        }

        string[] suffixes = ["VND", "USD", "EUR", "JPY", "GBP", "AUD", "CAD", "SGD", "CNY", "KRW", "THB", "₫", "đ", "$", "€", "£", "¥"];
        foreach (var s in suffixes)
        {
            if (span.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            {
                if (s is "VND" or "₫" or "đ") hasVndCurrency = true;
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
