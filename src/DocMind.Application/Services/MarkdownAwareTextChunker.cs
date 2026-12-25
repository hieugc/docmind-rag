using System.Text;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;

namespace DocMind.Application.Services;

/// <summary>
/// Structural Markdown chunker preserving headings, Markdown tables (with repeated headers on split),
/// fenced code blocks, and display LaTeX math blocks while falling back to sentence-aware overlap.
/// </summary>
public sealed partial class MarkdownAwareTextChunker : ITextChunker
{
    private static readonly char[] SentenceEndings = ['.', '!', '?', '。', '！', '？', '\n'];

    [GeneratedRegex(@"^(#{1,6})\s+.+$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^:?-+:?$")]
    private static partial Regex TableDelimiterCell();

    public IReadOnlyList<ChunkDraft> Chunk(
        IReadOnlyList<ParsedSegment> segments,
        int maxChars = 800,
        int overlapChars = 150)
    {
        if (maxChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxChars));
        if (overlapChars < 0 || overlapChars >= maxChars)
            throw new ArgumentOutOfRangeException(nameof(overlapChars));

        var drafts = new List<ChunkDraft>();
        var chunkIndex = 0;

        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment.Text)) continue;

            var blocks = ParseBlocks(segment.Text.Replace("\r\n", "\n").Replace('\r', '\n'));
            string? activeHeading = null;
            var current = new StringBuilder();

            void FlushCurrent()
            {
                if (current.Length == 0) return;
                var text = current.ToString();
                if (text.Length > 0)
                    drafts.Add(CreateDraft(chunkIndex++, text, segment));
                current.Clear();
            }

            string? HeadingPrefix()
            {
                if (string.IsNullOrEmpty(activeHeading)) return null;
                return activeHeading.Length + 2 <= maxChars / 4 ? activeHeading : null;
            }

            void FlushBefore(IReadOnlyList<string> nextChunks)
            {
                if (activeHeading is not null && current.ToString() == activeHeading &&
                    nextChunks.Any(chunk => chunk.StartsWith(activeHeading + "\n\n", StringComparison.Ordinal)))
                    current.Clear();
                FlushCurrent();
            }

            foreach (var block in blocks)
            {
                if (block.Kind == BlockKind.Heading)
                {
                    if (current.Length > 0) FlushCurrent();
                    activeHeading = block.Text;
                    if (block.Text.Length <= maxChars)
                    {
                        current.Append(block.Text);
                    }
                    else
                    {
                        foreach (var piece in SplitProseWithOverlap(block.Text, maxChars, overlapChars, prefix: null))
                            drafts.Add(CreateDraft(chunkIndex++, piece, segment));
                    }
                    continue;
                }

                if (block.Kind == BlockKind.HtmlTable)
                {
                    FlushCurrent();
                    foreach (var piece in SplitHtmlTable(block.Text, maxChars))
                        drafts.Add(CreateDraft(chunkIndex++, piece, segment));
                    continue;
                }

                if (block.Kind == BlockKind.Table)
                {
                    var separator = current.Length > 0 ? "\n\n" : string.Empty;
                    if (current.Length + separator.Length + block.Text.Length <= maxChars)
                    {
                        current.Append(separator).Append(block.Text);
                        continue;
                    }

                    if (block.Text.Length <= maxChars)
                    {
                        FlushCurrent();
                        current.Append(block.Text);
                        continue;
                    }

                    var tableChunks = SplitTablePreservingHeader(block.Text, maxChars, HeadingPrefix());
                    FlushBefore(tableChunks);
                    foreach (var tableChunk in tableChunks)
                        drafts.Add(CreateDraft(chunkIndex++, tableChunk, segment));
                    continue;
                }

                if (block.Kind is BlockKind.FencedCode or BlockKind.DisplayMath)
                {
                    var separator = current.Length > 0 ? "\n\n" : string.Empty;
                    if (current.Length + separator.Length + block.Text.Length <= maxChars)
                    {
                        current.Append(separator).Append(block.Text);
                        continue;
                    }

                    var prefix = HeadingPrefix();
                    var withPrefix = prefix is null ? block.Text : $"{prefix}\n\n{block.Text}";
                    if (withPrefix.Length <= maxChars)
                    {
                        FlushBefore([withPrefix]);
                        drafts.Add(CreateDraft(chunkIndex++, withPrefix, segment));
                    }
                    else if (block.Text.Length <= maxChars)
                    {
                        FlushCurrent();
                        drafts.Add(CreateDraft(chunkIndex++, block.Text, segment));
                    }
                    else
                    {
                        FlushCurrent();
                        drafts.Add(CreateDraft(chunkIndex++, withPrefix, segment));
                    }
                    continue;
                }

                var sep = current.Length > 0 ? "\n\n" : string.Empty;
                if (current.Length + sep.Length + block.Text.Length <= maxChars)
                {
                    current.Append(sep).Append(block.Text);
                    continue;
                }

                var proseChunks = SplitProseWithOverlap(block.Text, maxChars, overlapChars, HeadingPrefix());
                FlushBefore(proseChunks);
                if (proseChunks.Count == 1)
                {
                    current.Append(proseChunks[0]);
                }
                else
                {
                    for (var i = 0; i < proseChunks.Count - 1; i++)
                        drafts.Add(CreateDraft(chunkIndex++, proseChunks[i], segment));

                    current.Append(proseChunks[^1]);
                }
            }

            FlushCurrent();
        }

        return drafts;
    }

    private static List<MarkdownBlock> ParseBlocks(string text)
    {
        var lines = text.Split('\n');
        var blocks = new List<MarkdownBlock>();
        var i = 0;

        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                i++;
                continue;
            }

            if (trimmed.StartsWith("<table", StringComparison.OrdinalIgnoreCase))
            {
                var table = new StringBuilder(line);
                i++;
                while (!table.ToString().Contains("</table>", StringComparison.OrdinalIgnoreCase) && i < lines.Length)
                    table.Append('\n').Append(lines[i++]);
                blocks.Add(new MarkdownBlock(BlockKind.HtmlTable, table.ToString()));
                continue;
            }

            if (HeadingRegex().IsMatch(trimmed))
            {
                blocks.Add(new MarkdownBlock(BlockKind.Heading, TextNormalizer.Normalize(trimmed)));
                i++;
                continue;
            }

            var fenceLength = FenceLength(trimmed);
            if (fenceLength >= 3)
            {
                var sb = new StringBuilder(line);
                i++;
                while (i < lines.Length)
                {
                    sb.Append('\n').Append(lines[i]);
                    var closing = lines[i++].Trim();
                    var closingLength = FenceLength(closing);
                    if (closingLength >= fenceLength && closing[0] == trimmed[0] && closingLength == closing.Length)
                        break;
                }
                blocks.Add(new MarkdownBlock(BlockKind.FencedCode, sb.ToString()));
                continue;
            }

            if (trimmed.StartsWith("$$", StringComparison.Ordinal))
            {
                var sb = new StringBuilder(line);
                var closed = trimmed.Length > 2 && trimmed.EndsWith("$$", StringComparison.Ordinal);
                i++;
                if (!closed)
                {
                    while (i < lines.Length)
                    {
                        var mathLine = lines[i++];
                        sb.Append('\n').Append(mathLine);
                        if (mathLine.TrimEnd().EndsWith("$$", StringComparison.Ordinal)) break;
                    }
                }
                blocks.Add(new MarkdownBlock(BlockKind.DisplayMath, sb.ToString()));
                continue;
            }

            if (i + 1 < lines.Length && IsTableHeader(lines[i], lines[i + 1]))
            {
                var sb = new StringBuilder(lines[i]).Append('\n').Append(lines[i + 1]);
                i += 2;
                while (i < lines.Length && lines[i].Contains('|') && !IsNonTableBlockStart(lines[i].Trim()))
                {
                    sb.Append('\n').Append(lines[i]);
                    i++;
                }
                blocks.Add(new MarkdownBlock(BlockKind.Table, sb.ToString().Trim()));
                continue;
            }

            var para = new StringBuilder(line);
            i++;
            while (i < lines.Length)
            {
                if (IsBlockStart(lines, i)) break;
                para.Append('\n').Append(lines[i++]);
            }
            var normalized = TextNormalizer.Normalize(para.ToString());
            if (normalized.Length > 0)
                blocks.Add(new MarkdownBlock(BlockKind.Paragraph, normalized));
        }

        return blocks;
    }

    private static bool IsBlockStart(string[] lines, int i)
    {
        var trimmed = lines[i].Trim();
        return IsNonTableBlockStart(trimmed)
            || (i + 1 < lines.Length && IsTableHeader(trimmed, lines[i + 1]));
    }

    private static bool IsNonTableBlockStart(string trimmed)
        => trimmed.Length == 0 || HeadingRegex().IsMatch(trimmed) || FenceLength(trimmed) >= 3
            || trimmed.StartsWith("$$", StringComparison.Ordinal)
            || trimmed.StartsWith("<table", StringComparison.OrdinalIgnoreCase);

    private static int FenceLength(string line)
    {
        if (line.Length == 0 || line[0] is not ('`' or '~')) return 0;
        var length = 1;
        while (length < line.Length && line[length] == line[0]) length++;
        return length;
    }

    private static bool IsTableHeader(string headerLine, string separatorLine)
        => headerLine.Contains('|') && separatorLine.Trim().Trim('|').Split('|')
            .All(cell => TableDelimiterCell().IsMatch(cell.Trim()));

    private static List<string> SplitTablePreservingHeader(string tableText, int maxChars, string? headingPrefix)
    {
        var lines = tableText.Split('\n');
        if (lines.Length <= 2)
            return SplitOversizedAtomic(tableText, maxChars);

        var header = $"{lines[0]}\n{lines[1]}";
        var rowBudget = maxChars - header.Length - 1;
        var minimumRowBudget = lines.Skip(2).Any(row => row.Any(char.IsHighSurrogate)) ? 2 : 1;
        if (rowBudget < minimumRowBudget)
            return SplitOversizedAtomic(tableText, maxChars);

        var prefixHeader = header;
        var longestRegularRow = lines.Skip(2).Where(row => row.Length <= rowBudget).Select(row => row.Length).DefaultIfEmpty(0).Max();
        if (headingPrefix is not null && headingPrefix.Length + 2 + Math.Max(longestRegularRow, minimumRowBudget) <= rowBudget)
            prefixHeader = $"{headingPrefix}\n\n{header}";
        rowBudget = maxChars - prefixHeader.Length - 1;

        var chunks = new List<string>();
        var current = new StringBuilder(prefixHeader);
        var hasDataRows = false;

        for (var i = 2; i < lines.Length; i++)
        {
            var row = lines[i];
            if (current.Length + 1 + row.Length <= maxChars)
            {
                current.Append('\n').Append(row);
                hasDataRows = true;
                continue;
            }

            if (hasDataRows)
            {
                chunks.Add(current.ToString());
                current.Clear().Append(prefixHeader);
                hasDataRows = false;
            }

            if (current.Length + 1 + row.Length <= maxChars)
            {
                current.Append('\n').Append(row);
                hasDataRows = true;
            }
            else
                foreach (var piece in SplitOversizedAtomic(row, rowBudget))
                    chunks.Add($"{prefixHeader}\n{piece}");
        }

        if (hasDataRows)
            chunks.Add(current.ToString());

        return chunks;
    }

    private static List<string> SplitProseWithOverlap(string text, int maxChars, int overlapChars, string? prefix)
    {
        var effectivePrefix = string.IsNullOrEmpty(prefix) ? string.Empty : $"{prefix}\n\n";
        var budget = maxChars - effectivePrefix.Length;

        var effectiveOverlap = Math.Min(overlapChars, Math.Max(0, budget / 2));
        var results = new List<string>();
        var start = 0;

        while (start < text.Length)
        {
            var remaining = text.Length - start;
            if (remaining <= budget)
            {
                var tail = text[start..].Trim();
                if (tail.Length > 0) results.Add($"{effectivePrefix}{tail}");
                break;
            }

            var splitAt = SafeSliceEnd(text, start, FindSplitPoint(text, start, budget));
            var slice = text[start..splitAt].Trim();
            if (slice.Length > 0) results.Add($"{effectivePrefix}{slice}");

            var nextStart = MoveBeforeSurrogatePair(text, splitAt - effectiveOverlap);
            start = nextStart > start ? nextStart : splitAt;
        }

        return results;
    }

    private static List<string> SplitOversizedAtomic(string text, int maxChars)
    {
        var results = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var len = Math.Min(maxChars, text.Length - start);
            if (start + len < text.Length)
            {
                var nl = text.LastIndexOf('\n', start + len - 1, Math.Max(1, len / 2));
                if (nl > start) len = nl - start + 1;
            }
            var end = SafeSliceEnd(text, start, start + len);
            results.Add(text[start..end]);
            start = end;
        }
        return results;
    }

    private static int SafeSliceEnd(string text, int start, int end)
    {
        end = MoveBeforeSurrogatePair(text, end);
        if (end <= start)
            throw new ArgumentException("The chunk budget cannot hold one Unicode character.", "maxChars");
        return end;
    }

    private static int MoveBeforeSurrogatePair(string text, int index)
        => index > 0 && index < text.Length && char.IsSurrogatePair(text, index - 1) ? index - 1 : index;

    private static int FindSplitPoint(string text, int start, int maxChars)
    {
        var windowEnd = Math.Min(start + maxChars, text.Length);
        var minAcceptable = start + (int)(maxChars * 0.5);

        for (var i = windowEnd - 1; i >= minAcceptable; i--)
        {
            if (Array.IndexOf(SentenceEndings, text[i]) >= 0)
                return i + 1;
        }

        for (var i = windowEnd - 1; i >= minAcceptable; i--)
        {
            if (char.IsWhiteSpace(text[i]))
                return i + 1;
        }

        return windowEnd;
    }

    private static ChunkDraft CreateDraft(int index, string content, ParsedSegment segment)
    {
        var tokenEstimate = Math.Max(1, (int)Math.Ceiling(content.Length / 4.0));
        return new ChunkDraft(
            index,
            content,
            segment.PageNumber,
            segment.SectionTitle,
            tokenEstimate,
            segment.IsOcr,
            segment.OcrConfidence,
            segment.NeedsReview,
            segment.SourceMeta);
    }

    private static IReadOnlyList<string> SplitHtmlTable(string table, int maxChars)
    {
        if (table.Length <= maxChars) return [table];
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.Singleline;
        var opening = Regex.Match(table, @"<table\b[^>]*>", flags).Value;
        var header = Regex.Match(table, @"<thead\b[^>]*>.*?</thead>", flags).Value;
        var body = header.Length == 0 ? table : table.Replace(header, "", StringComparison.Ordinal);
        var rows = Regex.Matches(body, @"<tr\b[^>]*>.*?</tr>", flags).Select(m => m.Value).ToList();
        if (header.Length == 0 && rows.Count > 0 && rows[0].Contains("<th", StringComparison.OrdinalIgnoreCase))
        {
            header = "<thead>" + rows[0] + "</thead>";
            rows.RemoveAt(0);
        }
        if (rows.Count == 0) return [table];
        var prefix = opening + header + "<tbody>";
        const string suffix = "</tbody></table>";
        var chunks = new List<string>();
        var current = new StringBuilder(prefix);
        foreach (var row in rows)
        {
            if (current.Length > prefix.Length && current.Length + row.Length + suffix.Length > maxChars)
            {
                chunks.Add(current + suffix);
                current.Clear().Append(prefix);
            }
            current.Append(row);
        }
        if (current.Length > prefix.Length) chunks.Add(current + suffix);
        return chunks;
    }

    private enum BlockKind { Heading, Paragraph, Table, HtmlTable, FencedCode, DisplayMath }
    private sealed record MarkdownBlock(BlockKind Kind, string Text);
}
