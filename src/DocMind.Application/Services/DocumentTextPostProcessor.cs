using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public static partial class DocumentTextPostProcessor
{
    public const string LayoutOcr = "pdf-layout-ocr";

    [GeneratedRegex(@"\d+(?: +[lI]\b)?")]
    private static partial Regex Numbers();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[A-Za-z]{4,}")]
    private static partial Regex Word();

    [GeneratedRegex(@"(?<![\w-])([A-Za-z]{2,})-\n([a-z]{2,})(?![\w-])")]
    private static partial Regex BrokenWord();

    [GeneratedRegex(@"^(?:[-+*]\s|\d+[.)]\s|[#>]|\s{4}|\t)|[|`$=<>\\]")]
    private static partial Regex StructuredLine();

    // Only remove short blocks proven to be in a physical margin. Interior
    // repetitions, spreadsheet rows and OCR without geometry are not candidates.
    public static IReadOnlyList<ParsedSegment> NormalizeLayout(IReadOnlyList<ParsedSegment> segments,
        IReadOnlyDictionary<int, (double Bottom, double Top)> pageBounds, CancellationToken ct = default)
    {
        var occurrences = new Dictionary<(bool Top, string Text), HashSet<int>>();
        var margins = new Dictionary<int, bool>();
        var pagesWithBody = new HashSet<int>();
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < segments.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var s = segments[i];
            if (s.IsOcr || s.PageNumber is not int page || !pageBounds.TryGetValue(page, out var bounds)) continue;
            foreach (Match word in Word().Matches(s.Text)) words.Add(word.Value);
            if (pageBounds.Count < 3 || s.SourceMeta?.Bbox is not [_, var bottom, _, var top]) continue;
            var height = bounds.Top - bounds.Bottom;
            if (height <= 0) continue;
            var header = bottom >= bounds.Top - height * .08;
            if (!header && top > bounds.Bottom + height * .08)
            {
                pagesWithBody.Add(page);
                continue;
            }
            if (s.Text.Length > 120 || s.Text.Split('\n').Any(line => StructuredLine().IsMatch(line))) continue;
            margins[i] = header;
            foreach (var line in s.Text.Split('\n'))
            {
                var key = (header, MarginKey(line));
                if (!occurrences.TryGetValue(key, out var pages)) occurrences[key] = pages = [];
                pages.Add(page);
            }
        }

        var output = new List<ParsedSegment>();
        var native = new List<ParsedSegment>();
        int? previousPage = null;
        for (var i = 0; i < segments.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var s = segments[i];
            if (s.PageNumber != previousPage) native.Clear();
            previousPage = s.PageNumber;
            if (s.IsOcr)
            {
                if (!DuplicatesNative(s, native)) output.Add(s);
                continue;
            }
            if (margins.TryGetValue(i, out var header) && s.PageNumber is int page && pagesWithBody.Contains(page))
            {
                var remaining = string.Join('\n', s.Text.Split('\n').Where(line =>
                    occurrences[(header, MarginKey(line))].Count * 5 < pageBounds.Count * 3));
                if (string.IsNullOrWhiteSpace(remaining)) continue;
                s = s with { Text = remaining };
            }
            var cleaned = s with { Text = RepairProse(s.Text, words) };
            output.Add(cleaned);
            native.Add(cleaned);
        }
        return output;
    }

    private static string MarginKey(string line)
        => Spaces().Replace(Numbers().Replace(line, "#"), " ").Trim().ToUpperInvariant();

    public static bool DuplicatesNative(ParsedSegment ocr, IEnumerable<ParsedSegment> native)
    {
        if (ocr.SourceMeta?.Bbox is not [var l, var b, var r, var t]) return false;
        var text = Spaces().Replace(ocr.Text, " ");
        return native.Any(n => n.PageNumber == ocr.PageNumber && !n.IsOcr &&
            n.SourceMeta?.Bbox is [var x, var y, var endX, var endY] &&
            x >= l && y >= b && endX <= r && endY <= t && Spaces().Replace(n.Text, " ") == text);
    }

    public static string RepairProse(string text, IReadOnlySet<string>? vocabulary = null)
    {
        if (!text.Contains("-\n", StringComparison.Ordinal)) return text;
        var lines = text.Split('\n');
        var protectedLines = new bool[lines.Length];
        string? fence = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimStart();
            if (fence is not null)
            {
                protectedLines[i] = true;
                if (line.TrimEnd() == fence) fence = null;
            }
            else if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                fence = line[..line.TakeWhile(c => c == line[0]).Count()];
                protectedLines[i] = true;
            }
            else if (line.StartsWith("$$", StringComparison.Ordinal))
            {
                if (line.Length == 2 || !line.TrimEnd().EndsWith("$$", StringComparison.Ordinal)) fence = "$$";
                protectedLines[i] = true;
            }
            else protectedLines[i] = StructuredLine().IsMatch(lines[i]);
        }

        var start = 0;
        var lineNumber = 0;
        return BrokenWord().Replace(text, match =>
        {
            while (start + lines[lineNumber].Length < match.Index)
                start += lines[lineNumber++].Length + 1;
            if (protectedLines[lineNumber] || protectedLines[lineNumber + 1]) return match.Value;
            var suffix = match.Groups[2].Value;
            var joined = match.Groups[1].Value + suffix;
            if (vocabulary?.Contains(joined) == true ||
                suffix is "tion" or "tions" or "sion" or "ment" or "ments" or "ing" or "ation" or "ization" or "tional")
                return joined;
            return match.Value;
        });
    }

    public static IReadOnlyList<ParsedSegment> LinkCrossPageTables(IReadOnlyList<ParsedSegment> segments)
    {
        if (segments.Count < 2) return segments;

        var nonEmptyIndices = new List<int>(segments.Count);
        for (var i = 0; i < segments.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(segments[i].Text))
                nonEmptyIndices.Add(i);
        }
        if (nonEmptyIndices.Count < 2) return segments;

        var colCounts = new int[segments.Count];
        for (var k = 0; k < nonEmptyIndices.Count; k++)
        {
            var idx = nonEmptyIndices[k];
            if (TryGetTableColumnCount(segments[idx], out var cols))
                colCounts[idx] = cols;
        }

        ParsedSegment[]? updated = null;
        var pos = 0;
        while (pos < nonEmptyIndices.Count)
        {
            var firstIdx = nonEmptyIndices[pos];
            var cols = colCounts[firstIdx];
            if (cols < 2 || segments[firstIdx].PageNumber is not int startPage)
            {
                pos++;
                continue;
            }

            var runEndPos = pos;
            var expectedNextPage = startPage + 1;
            while (runEndPos + 1 < nonEmptyIndices.Count)
            {
                var nextIdx = nonEmptyIndices[runEndPos + 1];
                if (segments[nextIdx].PageNumber != expectedNextPage || colCounts[nextIdx] != cols)
                    break;
                runEndPos++;
                expectedNextPage++;
            }

            if (runEndPos > pos)
            {
                updated ??= segments.ToArray();
                var endPage = segments[nonEmptyIndices[runEndPos]].PageNumber!.Value;
                var baseTitle = StripPagePrefix(segments[firstIdx].SectionTitle);
                var sharedTitle = string.IsNullOrWhiteSpace(baseTitle)
                    || string.Equals(baseTitle, "table", StringComparison.OrdinalIgnoreCase)
                    ? $"Pages {startPage}–{endPage} — table"
                    : $"{baseTitle} (Pages {startPage}–{endPage})";
                var sharedBranch = new DocumentBranch(
                    $"table-pages-{startPage}-{endPage}",
                    DocumentNodeType.Table,
                    sharedTitle,
                    new DocumentSourceMeta(Page: startPage));

                for (var r = pos; r <= runEndPos; r++)
                {
                    var segIdx = nonEmptyIndices[r];
                    var seg = updated[segIdx];
                    updated[segIdx] = seg with
                    {
                        SectionTitle = sharedTitle,
                        TreePath = [sharedBranch]
                    };
                }
            }

            pos = runEndPos + 1;
        }

        return updated ?? segments;
    }

    internal static bool TryGetTableColumnCount(ParsedSegment segment, out int columns)
    {
        columns = 0;
        var unwrapped = UnwrapFencedHtmlTable(segment.Text);
        if (unwrapped.StartsWith("<table", StringComparison.OrdinalIgnoreCase))
        {
            var firstRow = FirstHtmlRowRegex().Match(unwrapped);
            if (!firstRow.Success) return false;
            var total = 0;
            foreach (Match cell in HtmlCellColSpanRegex().Matches(firstRow.Value))
            {
                if (cell.Groups[1].Success && int.TryParse(cell.Groups[1].Value, out var span) && span > 0)
                    total += span;
                else
                    total++;
            }
            columns = total;
            return columns >= 2;
        }

        var lines = unwrapped.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length >= 2 && lines[0].Contains('|') && lines[1].Contains('|') && MarkdownTableSeparatorRegex().IsMatch(lines[1]))
        {
            var parts = lines[0].Trim().Trim('|').Split('|');
            columns = parts.Length;
            return columns >= 2;
        }

        return false;
    }

    internal static string UnwrapFencedHtmlTable(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal)) return trimmed;
        var firstNewline = trimmed.IndexOf('\n');
        var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (firstNewline <= 0 || lastFence <= firstNewline) return trimmed;
        var header = trimmed[..firstNewline].Trim();
        if (header is not ("```" or "```html" or "```markdown" or "```md")) return trimmed;
        var trailing = trimmed[(lastFence + 3)..];
        if (!string.IsNullOrWhiteSpace(trailing)) return trimmed;
        var inner = trimmed[(firstNewline + 1)..lastFence].Trim();
        return inner.StartsWith("<table", StringComparison.OrdinalIgnoreCase)
            && inner.EndsWith("</table>", StringComparison.OrdinalIgnoreCase)
            ? inner
            : trimmed;
    }

    private static string StripPagePrefix(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var cleaned = PagePrefixRegex().Replace(title.Trim(), string.Empty).Trim();
        return PageRangeSuffixRegex().Replace(cleaned, string.Empty).Trim();
    }

    [GeneratedRegex(@"<tr\b[^>]*>.*?</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex FirstHtmlRowRegex();

    [GeneratedRegex(@"<t[dh]\b(?:[^>]*\bcolspan\s*=\s*[""']?(\d+)[""']?)?[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlCellColSpanRegex();

    [GeneratedRegex(@"^\|?\s*:?-{2,}:?\s*(?:\|\s*:?-{2,}:?\s*)+\|?$")]
    private static partial Regex MarkdownTableSeparatorRegex();

    [GeneratedRegex(@"^(?:Pages?\s+\d+(?:[–-]\d+)?\s*[—:-]\s*)")]
    private static partial Regex PagePrefixRegex();

    [GeneratedRegex(@"\s*\(Pages\s+\d+[–-]\d+\)$")]
    private static partial Regex PageRangeSuffixRegex();
}
