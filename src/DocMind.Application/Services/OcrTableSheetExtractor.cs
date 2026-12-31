using System.Net;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public sealed record OcrTableExtractionResult(
    IReadOnlyList<ParsedSegment> Segments,
    IReadOnlyList<ParsedSheet> Sheets);

public static partial class OcrTableSheetExtractor
{
    private const int MinColumns = 2;
    private const int MaxColumns = 256;
    private const int MaxColSpanBanner = 20;
    private const int MaxSheetNameLength = 100;

    public static OcrTableExtractionResult ExtractAndBind(IReadOnlyList<ParsedSegment> segments)
    {
        if (segments.Count == 0)
            return new OcrTableExtractionResult(segments, []);

        ParsedSegment[]? updated = null;
        var sheets = new List<ParsedSheet>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var existing in segments)
        {
            if (!string.IsNullOrWhiteSpace(existing.SourceMeta?.Sheet))
                usedNames.Add(existing.SourceMeta.Sheet);
            if (!string.IsNullOrWhiteSpace(existing.Table?.Name))
                usedNames.Add(existing.Table.Name);
        }

        var index = 0;
        var tableCounter = 0;
        while (index < segments.Count)
        {
            var seg = segments[index];
            if (seg.Table is not null
                || !string.IsNullOrWhiteSpace(seg.SourceMeta?.Sheet)
                || string.IsNullOrWhiteSpace(seg.Text))
            {
                index++;
                continue;
            }

            var groupEnd = index;
            var groupKey = GetCrossPageTableKey(seg);
            if (groupKey is not null)
            {
                while (groupEnd + 1 < segments.Count
                       && string.Equals(GetCrossPageTableKey(segments[groupEnd + 1]), groupKey, StringComparison.Ordinal))
                {
                    groupEnd++;
                }
            }

            var groupCount = groupEnd - index + 1;
            var parsedTables = new List<List<string[]>>(groupCount);
            var validGroup = true;
            for (var i = index; i <= groupEnd; i++)
            {
                var candidate = segments[i];
                if (candidate.Table is not null
                    || !string.IsNullOrWhiteSpace(candidate.SourceMeta?.Sheet)
                    || !TryParseTable(candidate.IsOcr ? OcrAmountReview.Mask(candidate.Text, forCalculation: true) : candidate.Text,
                        groupCount == 1, out var rows))
                {
                    validGroup = false;
                    break;
                }
                parsedTables.Add(rows);
            }

            if (validGroup && parsedTables.Count > 0)
            {
                var header = parsedTables[0][0];
                var colCount = header.Length;
                if (colCount >= MinColumns && colCount <= MaxColumns
                    && AllCompatibleWidth(parsedTables, colCount))
                {
                    var allRows = new List<ParsedTableRow> { new(1, header) };
                    var segmentBindings = new List<(int SegmentIndex, int RowStart, int RowEnd)>(groupCount);
                    var nextRowNumber = 2;

                    for (var g = 0; g < groupCount; g++)
                    {
                        var tableRows = parsedTables[g];
                        var startIndex = g == 0
                            ? 1
                            : (RowsEqual(tableRows[0], header) ? 1 : 0);

                        var rowStart = nextRowNumber;
                        for (var r = startIndex; r < tableRows.Count; r++)
                        {
                            var normalized = NormalizeRowWidth(tableRows[r], colCount);
                            allRows.Add(new ParsedTableRow(nextRowNumber++, normalized));
                        }
                        var rowEnd = nextRowNumber - 1;
                        if (rowEnd >= rowStart)
                            segmentBindings.Add((index + g, rowStart, rowEnd));
                    }

                    if (allRows.Count >= 2 && segmentBindings.Count > 0)
                    {
                        tableCounter++;
                        var sheetName = BuildUniqueSheetName(segments[index], tableCounter, usedNames);
                        updated ??= segments.ToArray();
                        foreach (var (segIdx, rowStart, rowEnd) in segmentBindings)
                        {
                            var current = updated[segIdx];
                            var baseMeta = current.SourceMeta ?? new DocumentSourceMeta(Page: current.PageNumber);
                            var updatedMeta = baseMeta with
                            {
                                Sheet = sheetName,
                                RowStart = rowStart,
                                RowEnd = rowEnd
                            };
                            // Preserve distinct per-page child nodes under the shared cross-page branch so
                            // SpreadsheetProfiles and citation provenance keep exact per-page row ranges and bboxes.
                            var treePath = groupCount > 1 && current.TreePath is [{ } parentBranch]
                                ? new[]
                                {
                                    parentBranch,
                                    new DocumentBranch(
                                        $"page-{current.PageNumber ?? segIdx}-{segIdx}",
                                        DocumentNodeType.Table,
                                        current.PageNumber is int page ? $"Page {page}" : $"Segment {segIdx + 1}",
                                        updatedMeta)
                                }
                                : current.TreePath;
                            updated[segIdx] = current with
                            {
                                SourceMeta = updatedMeta,
                                TreePath = treePath
                            };
                        }
                        sheets.Add(new ParsedSheet(sheetName, allRows));
                    }
                }
            }

            index = groupEnd + 1;
        }

        return new OcrTableExtractionResult(updated ?? segments, sheets);
    }

    private static string? GetCrossPageTableKey(ParsedSegment segment)
    {
        if (segment.TreePath is [{ Key: { } key }]
            && key.StartsWith("table-pages-", StringComparison.Ordinal))
        {
            return key;
        }
        return null;
    }

    private static bool TryParseTable(string rawText, bool singleRegion, out List<string[]> rows)
    {
        rows = [];
        var unwrapped = DocumentTextPostProcessor.UnwrapFencedHtmlTable(rawText);
        if (unwrapped.StartsWith("<table", StringComparison.OrdinalIgnoreCase))
            return TryParseHtmlTable(unwrapped, singleRegion, out rows);

        return TryParseMarkdownTable(unwrapped, out rows);
    }

    private static bool TryParseHtmlTable(string html, bool singleRegion, out List<string[]> rows)
    {
        rows = [];
        // Reject nested tables to avoid corrupting structured rows (safe fallback to HTML chunk).
        if (HtmlTableOpenRegex().Matches(html).Count != 1)
            return false;

        var note = singleRegion ? ReadQuoteNote(html) : null;
        var rowMatches = HtmlRowRegex().Matches(note?.WithoutFooter ?? html);
        if (rowMatches.Count < 2)
            return false;

        var parsedRaw = new List<List<(string Text, int ColSpan)>>(rowMatches.Count);
        foreach (Match rowMatch in rowMatches)
        {
            var cellMatches = HtmlCellRegex().Matches(rowMatch.Groups[1].Value);
            if (cellMatches.Count == 0)
                continue;

            var rowCells = new List<(string Text, int ColSpan)>(cellMatches.Count);
            foreach (Match cellMatch in cellMatches)
            {
                var attrs = cellMatch.Groups[1].Value;
                var rowSpanMatch = RowSpanRegex().Match(attrs);
                if (rowSpanMatch.Success
                    && int.TryParse(rowSpanMatch.Groups[1].Value, out var rowSpan)
                    && rowSpan > 1)
                {
                    return false;
                }

                var colSpan = 1;
                var colSpanMatch = ColSpanRegex().Match(attrs);
                if (colSpanMatch.Success)
                {
                    if (!int.TryParse(colSpanMatch.Groups[1].Value, out colSpan)
                        || colSpan < 1
                        || colSpan > MaxColSpanBanner)
                    {
                        return false;
                    }
                }

                var text = CleanHtmlCell(cellMatch.Groups[2].Value);
                rowCells.Add((text, colSpan));
            }

            if (rowCells.Count > 0)
                parsedRaw.Add(rowCells);
        }

        if (parsedRaw.Count < 2)
            return false;

        // If row 0 is a single full-width banner/title row (colspan == column count of row 1), promote row 1 to header.
        var startRow = 0;
        if (parsedRaw[0].Count == 1
            && parsedRaw[0][0].ColSpan >= MinColumns
            && parsedRaw[1].Count >= MinColumns
            && parsedRaw[1].All(c => c.ColSpan == 1)
            && parsedRaw[0][0].ColSpan == parsedRaw[1].Count)
        {
            startRow = 1;
        }

        for (var i = startRow; i < parsedRaw.Count; i++)
        {
            var rowCells = parsedRaw[i];
            if (rowCells.Any(c => c.ColSpan > 1))
                return false;
            rows.Add(rowCells.Select(c => c.Text).ToArray());
        }

        if (note is not null) BindQuoteNote(rows, note);
        return rows.Count >= 2 && rows[0].Length >= MinColumns;
    }

    private static bool TryParseMarkdownTable(string text, out List<string[]> rows)
    {
        rows = [];
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 3)
            return false;

        if (!lines[0].Contains('|') || !lines[1].Contains('|') || !MarkdownSeparatorRegex().IsMatch(lines[1]))
            return false;

        var header = ParseMarkdownRow(lines[0]);
        if (header.Length < MinColumns)
            return false;

        rows.Add(header);
        for (var i = 2; i < lines.Length; i++)
        {
            if (!lines[i].Contains('|'))
                break;
            var cells = ParseMarkdownRow(lines[i]);
            if (cells.Length > 0)
                rows.Add(cells);
        }

        return rows.Count >= 2;
    }

    private static string[] ParseMarkdownRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|') && !trimmed.EndsWith(@"\|", StringComparison.Ordinal))
            trimmed = trimmed[..^1];

        var parts = UnescapedPipeRegex().Split(trimmed);
        var result = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            var cell = parts[i].Replace(@"\|", "|", StringComparison.Ordinal).Trim();
            cell = MarkdownInlineEmphasisRegex().Replace(cell, "$1");
            result[i] = CollapseSpacesRegex().Replace(cell, " ").Trim();
        }
        return result;
    }

    private static string CleanHtmlCell(string rawHtml)
    {
        var withBreaks = HtmlBreakRegex().Replace(rawHtml, " ");
        var stripped = HtmlTagRegex().Replace(withBreaks, " ");
        var decoded = WebUtility.HtmlDecode(stripped);
        return CollapseSpacesRegex().Replace(decoded, " ").Trim();
    }

    private static bool AllCompatibleWidth(List<List<string[]>> tables, int colCount)
    {
        var totalDataRows = 0;
        var exactMatches = 0;

        for (var t = 0; t < tables.Count; t++)
        {
            var table = tables[t];
            var startIdx = t == 0 ? 1 : 0;
            for (var r = startIdx; r < table.Count; r++)
            {
                var len = table[r].Length;
                if (len > colCount)
                    return false;
                totalDataRows++;
                if (len == colCount)
                    exactMatches++;
            }
        }

        return totalDataRows > 0 && exactMatches * 2 >= totalDataRows;
    }

    private static string[] NormalizeRowWidth(string[] row, int colCount)
    {
        if (row.Length == colCount) return row;
        var padded = new string[colCount];
        Array.Copy(row, padded, row.Length);
        for (var i = row.Length; i < colCount; i++)
            padded[i] = string.Empty;
        return padded;
    }

    private static bool RowsEqual(string[] a, string[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i].Trim(), b[i].Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static string BuildUniqueSheetName(ParsedSegment firstSegment, int tableCounter, HashSet<string> usedNames)
    {
        var baseName = firstSegment.SectionTitle?.Trim();
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = firstSegment.PageNumber is int page
                ? $"Page {page} — Table {tableCounter}"
                : $"Table {tableCounter}";
        }

        if (baseName.Length > MaxSheetNameLength)
            baseName = baseName[..MaxSheetNameLength].TrimEnd();

        if (usedNames.Add(baseName))
            return baseName;

        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{baseName} ({suffix})";
            if (usedNames.Add(candidate))
                return candidate;
        }
    }

    [GeneratedRegex(@"<table\b", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTableOpenRegex();

    [GeneratedRegex(@"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlRowRegex();

    [GeneratedRegex(@"<t[dh]\b([^>]*)>(.*?)</t[dh]>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlCellRegex();

    [GeneratedRegex(@"\browspan\s*=\s*[""']?(\d+)[""']?", RegexOptions.IgnoreCase)]
    private static partial Regex RowSpanRegex();

    [GeneratedRegex(@"\bcolspan\s*=\s*[""']?(\d+)[""']?", RegexOptions.IgnoreCase)]
    private static partial Regex ColSpanRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex CollapseSpacesRegex();

    [GeneratedRegex(@"^\|?\s*:?-{2,}:?\s*(?:\|\s*:?-{2,}:?\s*)+\|?$")]
    private static partial Regex MarkdownSeparatorRegex();

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex UnescapedPipeRegex();

    [GeneratedRegex(@"(?:\*\*|__|`)(.+?)(?:\*\*|__|`)")]
    private static partial Regex MarkdownInlineEmphasisRegex();
}
