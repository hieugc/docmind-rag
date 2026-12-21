using System.Text;
using DocMind.Application.Abstractions;

namespace DocMind.Application.Services;

/// <summary>
/// Sentence-aware recursive text chunker that preserves page and section metadata
/// while maintaining configurable character overlap between consecutive chunks.
/// </summary>
public sealed class RecursiveTextChunker : ITextChunker
{
    private static readonly char[] SentenceEndings = ['.', '!', '?', '\n'];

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
            var normalized = TextNormalizer.Normalize(NormalizeWhitespace(segment.Text));
            if (string.IsNullOrWhiteSpace(normalized)) continue;

            var start = 0;
            while (start < normalized.Length)
            {
                var remaining = normalized.Length - start;
                if (remaining <= maxChars)
                {
                    var tail = normalized[start..].Trim();
                    if (tail.Length > 0)
                    {
                        drafts.Add(CreateDraft(chunkIndex++, tail, segment));
                    }
                    break;
                }

                var splitAt = FindSplitPoint(normalized, start, maxChars);
                var slice = normalized[start..splitAt].Trim();
                if (slice.Length > 0)
                {
                    drafts.Add(CreateDraft(chunkIndex++, slice, segment));
                }

                var nextStart = splitAt - overlapChars;
                start = nextStart > start ? nextStart : splitAt;
            }
        }

        return drafts;
    }

    private static int FindSplitPoint(string text, int start, int maxChars)
    {
        var windowEnd = Math.Min(start + maxChars, text.Length);
        var minAcceptable = start + (int)(maxChars * 0.5);

        // Prefer splitting on sentence boundaries in the second half of the window.
        for (var i = windowEnd - 1; i >= minAcceptable; i--)
        {
            if (Array.IndexOf(SentenceEndings, text[i]) >= 0)
            {
                return i + 1;
            }
        }

        // Fall back to a word boundary.
        for (var i = windowEnd - 1; i >= minAcceptable; i--)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i + 1;
            }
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

    private static string NormalizeWhitespace(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        var sb = new StringBuilder(input.Length);
        var prevWasNewline = false;
        foreach (var ch in input.Replace("\r\n", "\n"))
        {
            if (ch == '\n')
            {
                if (!prevWasNewline) sb.Append('\n');
                prevWasNewline = true;
            }
            else
            {
                sb.Append(ch);
                prevWasNewline = false;
            }
        }

        return sb.ToString().Trim();
    }
}
