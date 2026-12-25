using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;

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
}
