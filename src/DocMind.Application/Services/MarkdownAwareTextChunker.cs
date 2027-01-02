using System.Text;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public enum MarkdownBlockKind { Heading, Paragraph, Table, HtmlTable, FencedCode, DisplayMath }
public sealed record MarkdownBlock(MarkdownBlockKind Kind, string Text);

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
                if (block.Kind == MarkdownBlockKind.Heading)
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

                if (block.Kind == MarkdownBlockKind.HtmlTable)
                {
                    FlushCurrent();
                    foreach (var piece in SplitHtmlTable(block.Text, maxChars))
                        drafts.Add(CreateDraft(chunkIndex++, piece, segment));
                    continue;
                }

                if (block.Kind == MarkdownBlockKind.Table)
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

                if (block.Kind is MarkdownBlockKind.FencedCode or MarkdownBlockKind.DisplayMath)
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
                    else if (block.Kind is MarkdownBlockKind.FencedCode or MarkdownBlockKind.DisplayMath && block.Text.Length > maxChars * 4)
                    {
                        FlushCurrent();
                        foreach (var piece in SplitTextOnWordBounds(block.Text, maxChars))
                        {
                            if (drafts.Count >= 5_000) break;
                            drafts.Add(CreateDraft(chunkIndex++, piece, segment));
                        }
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

    /// <summary>
    /// Partitions a full-page OCR markdown transcript into typed segments (<c>plain_text</c>,
    /// <c>table</c>, <c>isolate_formula</c>) with <c>Bbox = null</c> while preserving malformed
    /// unclosed HTML tables as <c>table</c> so downstream validators and table extractors inspect them.
    /// </summary>
    public static IReadOnlyList<ParsedSegment> SplitIntoTypedSegments(
        string pageMarkdown,
        int pageNumber,
        bool isOcr,
        double? ocrConfidence,
        bool pageNeedsReview,
        string extractionMethod = "fullpage_v2")
    {
        if (string.IsNullOrWhiteSpace(pageMarkdown)) return [];
        var blocks = ParseBlocks(pageMarkdown.Replace("\r\n", "\n").Replace('\r', '\n'));
        var segments = new List<ParsedSegment>(blocks.Count);
        var proseBuffer = new StringBuilder();
        string? latestHeading = null;

        void FlushProse()
        {
            if (proseBuffer.Length == 0) return;
            var prose = proseBuffer.ToString().Trim();
            proseBuffer.Clear();
            if (prose.Length == 0) return;
            var meta = new DocumentSourceMeta(Page: pageNumber, Bbox: null, RegionType: "plain_text", ExtractionMethod: extractionMethod);
            var title = string.IsNullOrWhiteSpace(latestHeading)
                ? $"Page {pageNumber} — plain_text"
                : latestHeading.TrimStart('#', ' ');
            segments.Add(new ParsedSegment(prose, pageNumber, title, isOcr, ocrConfidence, pageNeedsReview, meta));
        }

        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case MarkdownBlockKind.HtmlTable:
                case MarkdownBlockKind.Table:
                {
                    FlushProse();
                    var tableText = block.Text.Trim();
                    if (tableText.Length == 0) break;
                    var check = OcrQualityValidator.Validate(tableText, "table", ocrConfidence ?? 0.9, 0.75, ignoreScalarConfidence: true);
                    var meta = new DocumentSourceMeta(Page: pageNumber, Bbox: null, RegionType: "table", ExtractionMethod: extractionMethod);
                    segments.Add(new ParsedSegment(
                        tableText,
                        pageNumber,
                        $"Page {pageNumber} — table",
                        isOcr,
                        ocrConfidence,
                        pageNeedsReview || check.ForceNeedsReview,
                        meta));
                    break;
                }
                case MarkdownBlockKind.DisplayMath:
                {
                    FlushProse();
                    var formulaText = block.Text.Trim();
                    if (formulaText.Length == 0) break;
                    var check = OcrQualityValidator.Validate(formulaText, "isolate_formula", ocrConfidence ?? 0.9, 0.75, ignoreScalarConfidence: true);
                    var meta = new DocumentSourceMeta(Page: pageNumber, Bbox: null, RegionType: "isolate_formula", ExtractionMethod: extractionMethod);
                    segments.Add(new ParsedSegment(
                        formulaText,
                        pageNumber,
                        $"Page {pageNumber} — isolate_formula",
                        isOcr,
                        ocrConfidence,
                        pageNeedsReview || check.ForceNeedsReview,
                        meta));
                    break;
                }
                case MarkdownBlockKind.Heading:
                {
                    latestHeading = block.Text;
                    if (proseBuffer.Length > 0) proseBuffer.Append("\n\n");
                    proseBuffer.Append(block.Text);
                    break;
                }
                default:
                {
                    if (proseBuffer.Length > 0) proseBuffer.Append("\n\n");
                    proseBuffer.Append(block.Text);
                    break;
                }
            }
        }

        FlushProse();
        return segments;
    }

    public static List<MarkdownBlock> ParseBlocks(string text)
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
                var openCount = CountOccurrencesIgnoreCase(line, "<table");
                var closeCount = CountOccurrencesIgnoreCase(line, "</table>");
                i++;
                while ((closeCount == 0 || openCount > closeCount) && i < lines.Length)
                {
                    var nextLine = lines[i++];
                    table.Append('\n').Append(nextLine);
                    openCount += CountOccurrencesIgnoreCase(nextLine, "<table");
                    closeCount += CountOccurrencesIgnoreCase(nextLine, "</table>");
                }
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.HtmlTable, table.ToString()));
                continue;
            }

            if (HeadingRegex().IsMatch(trimmed))
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Heading, TextNormalizer.Normalize(trimmed)));
                i++;
                continue;
            }

            var fenceLength = FenceLength(trimmed);
            if (fenceLength >= 3)
            {
                var sb = new StringBuilder(line);
                var bodySb = new StringBuilder();
                i++;
                while (i < lines.Length)
                {
                    var currentLine = lines[i++];
                    sb.Append('\n').Append(currentLine);
                    var closing = currentLine.Trim();
                    var closingLength = FenceLength(closing);
                    if (closingLength >= fenceLength && closing[0] == trimmed[0] && closingLength == closing.Length)
                        break;
                    if (bodySb.Length > 0) bodySb.Append('\n');
                    bodySb.Append(currentLine);
                }
                var unwrapped = bodySb.ToString().Trim();
                if (unwrapped.StartsWith("<table", StringComparison.OrdinalIgnoreCase))
                {
                    blocks.Add(new MarkdownBlock(MarkdownBlockKind.HtmlTable, unwrapped));
                }
                else
                {
                    blocks.Add(new MarkdownBlock(MarkdownBlockKind.FencedCode, sb.ToString()));
                }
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
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.DisplayMath, sb.ToString()));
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
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Table, sb.ToString().Trim()));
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
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph, normalized));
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
        var tokenEstimate = EmbeddingBatchExecutor.EstimateTokens(content);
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

    private static int CountOccurrencesIgnoreCase(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private static IReadOnlyList<string> SplitHtmlTable(string table, int maxChars)
    {
        if (table.Length <= maxChars) return [table];
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.Singleline;
        var openMatch = Regex.Match(table, @"<table\b[^>]*>", flags);
        var opening = openMatch.Success ? openMatch.Value : "<table>";
        const string suffix = "</tbody></table>";

        ExtractTopLevelHtmlTableParts(table, out var header, out var rows);
        var repeatedHeaderRow = string.Empty;
        if (header.Length == 0 && rows.Count > 0 && rows[0].Contains("<th", StringComparison.OrdinalIgnoreCase))
        {
            header = "<thead>" + rows[0] + "</thead>";
            rows.RemoveAt(0);
        }
        else if (header.Length == 0 && rows.Count > 1
            && opening.Length + rows[0].Length + "<tbody>".Length + suffix.Length < maxChars * 0.65)
        {
            repeatedHeaderRow = rows[0];
            rows.RemoveAt(0);
        }

        if (rows.Count == 0)
            return SplitOversizedHtmlFallback(opening, header, table, suffix, maxChars);

        var prefix = opening + header + "<tbody>" + repeatedHeaderRow;
        if (prefix.Length + suffix.Length >= maxChars - 16)
        {
            prefix = opening + header + "<tbody>";
            if (!string.IsNullOrEmpty(repeatedHeaderRow))
                rows.Insert(0, repeatedHeaderRow);
            if (prefix.Length + suffix.Length >= maxChars - 16)
                prefix = opening + "<tbody>";
        }

        var chunks = new List<string>();
        var current = new StringBuilder(prefix);
        foreach (var row in rows)
        {
            if (current.Length > prefix.Length && current.Length + row.Length + suffix.Length > maxChars)
            {
                chunks.Add(current + suffix);
                current.Clear().Append(prefix);
            }

            if (current.Length + row.Length + suffix.Length <= maxChars)
            {
                current.Append(row);
            }
            else
            {
                if (current.Length > prefix.Length)
                {
                    chunks.Add(current + suffix);
                    current.Clear().Append(prefix);
                }

                foreach (var splitChunk in SplitOversizedHtmlRow(prefix, row, suffix, maxChars))
                    chunks.Add(splitChunk);
            }
        }
        if (current.Length > prefix.Length) chunks.Add(current + suffix);
        return chunks.Count > 0 ? chunks : [table];
    }

    private static void ExtractTopLevelHtmlTableParts(string table, out string thead, out List<string> bodyRows)
    {
        thead = string.Empty;
        bodyRows = [];
        var matches = HtmlStructureTagRegex().Matches(table);
        var tableDepth = 0;
        var theadStart = -1;
        var inThead = false;
        var rowStart = -1;
        var rowDepth = 0;

        foreach (Match m in matches)
        {
            var tag = m.Value;
            if (tag.StartsWith("<table", StringComparison.OrdinalIgnoreCase))
            {
                tableDepth++;
            }
            else if (tag.StartsWith("</table", StringComparison.OrdinalIgnoreCase))
            {
                if (tableDepth > 0) tableDepth--;
            }
            else if (tableDepth == 1)
            {
                if (tag.StartsWith("<thead", StringComparison.OrdinalIgnoreCase))
                {
                    if (!inThead && thead.Length == 0)
                    {
                        inThead = true;
                        theadStart = m.Index;
                    }
                }
                else if (tag.StartsWith("</thead", StringComparison.OrdinalIgnoreCase))
                {
                    if (inThead)
                    {
                        inThead = false;
                        thead = table[theadStart..(m.Index + m.Length)];
                    }
                }
                else if (!inThead)
                {
                    if (tag.StartsWith("<tr", StringComparison.OrdinalIgnoreCase))
                    {
                        if (rowDepth == 0) rowStart = m.Index;
                        rowDepth++;
                    }
                    else if (tag.StartsWith("</tr", StringComparison.OrdinalIgnoreCase) && rowDepth > 0)
                    {
                        rowDepth--;
                        if (rowDepth == 0 && rowStart >= 0)
                        {
                            bodyRows.Add(table[rowStart..(m.Index + m.Length)]);
                            rowStart = -1;
                        }
                    }
                }
            }
        }
    }

    private static List<string> SplitOversizedHtmlRow(string prefix, string row, string suffix, int maxChars)
    {
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.Singleline;
        var cellMatches = Regex.Matches(row, @"<t[dh]\b[^>]*>.*?</t[dh]>", flags);
        if (cellMatches.Count == 0)
        {
            var stripped = Regex.Replace(row, @"<[^>]+>", " ").Trim();
            var payload = string.IsNullOrEmpty(stripped) ? row : stripped;
            const string rowWrapStart = "<tr><td>";
            const string rowWrapEnd = "</td></tr>";
            var budget = Math.Max(1, maxChars - prefix.Length - suffix.Length - rowWrapStart.Length - rowWrapEnd.Length);
            return SplitTextOnWordBounds(payload, budget)
                .Select(piece => $"{prefix}{rowWrapStart}{piece}{rowWrapEnd}{suffix}")
                .ToList();
        }

        // Keep compact leading label cells on every fragment while splitting oversized cell bodies.
        var maxIdx = 0;
        for (var i = 1; i < cellMatches.Count; i++)
        {
            if (cellMatches[i].Value.Length > cellMatches[maxIdx].Value.Length)
                maxIdx = i;
        }

        var leadCells = new StringBuilder();
        for (var i = 0; i < cellMatches.Count; i++)
        {
            if (i == maxIdx) continue;
            var candidate = leadCells.ToString() + cellMatches[i].Value;
            if (prefix.Length + candidate.Length + 32 + suffix.Length < maxChars)
                leadCells.Append(cellMatches[i].Value);
        }

        var bigCell = cellMatches[maxIdx].Value;
        var openCell = Regex.Match(bigCell, @"^<t[dh]\b[^>]*>", flags).Value;
        var closeCell = bigCell.EndsWith("</th>", StringComparison.OrdinalIgnoreCase) ? "</th>" : "</td>";
        var inner = bigCell[openCell.Length..^closeCell.Length];
        var fixedWrap = $"{prefix}<tr>{leadCells}{openCell}";
        var endWrap = $"{closeCell}</tr>{suffix}";
        var cellBudget = maxChars - fixedWrap.Length - endWrap.Length;
        if (cellBudget < 16)
        {
            fixedWrap = $"{prefix}<tr>{openCell}";
            cellBudget = Math.Max(1, maxChars - fixedWrap.Length - endWrap.Length);
        }

        return SplitTextOnWordBounds(inner, cellBudget)
            .Select(piece => $"{fixedWrap}{piece}{endWrap}")
            .ToList();
    }

    private static List<string> SplitOversizedHtmlFallback(string opening, string header, string table, string suffix, int maxChars)
    {
        var prefix = opening + header + "<tbody><tr><td>";
        var fullSuffix = "</td></tr>" + suffix;
        if (prefix.Length + fullSuffix.Length >= maxChars - 16)
            prefix = opening + "<tbody><tr><td>";
        var budget = Math.Max(1, maxChars - prefix.Length - fullSuffix.Length);
        var plain = Regex.Replace(table, @"<[^>]+>", " ").Trim();
        return SplitTextOnWordBounds(string.IsNullOrEmpty(plain) ? table : plain, budget)
            .Select(piece => $"{prefix}{piece}{fullSuffix}")
            .ToList();
    }

    private static List<string> SplitTextOnWordBounds(string text, int maxChars)
    {
        var results = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            if (text.Length - start <= maxChars)
            {
                results.Add(text[start..].Trim());
                break;
            }
            var end = start + maxChars;
            var split = text.LastIndexOfAny([' ', '\n', '\t'], end - 1, Math.Min(maxChars / 2, end - start));
            if (split > start) end = split + 1;
            end = MoveBeforeSurrogatePair(text, end);
            if (end <= start)
                end = start + (char.IsSurrogatePair(text, start) ? 2 : 1);
            results.Add(text[start..end].TrimEnd());
            start = end;
            while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        }
        return results;
    }

    [GeneratedRegex(@"</?(?:table|thead|tr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlStructureTagRegex();
}
