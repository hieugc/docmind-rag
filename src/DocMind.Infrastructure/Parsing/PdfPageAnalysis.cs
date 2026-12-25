using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace DocMind.Infrastructure.Parsing;

internal sealed record PdfContentBlock(string Text, PdfRect Box, bool Review = false, bool Heading = false)
{
    public double Width => Box.Right - Box.Left;
    public double Height => Box.Top - Box.Bottom;
}

// Run only on the PdfPig reader thread. No PdfPig object crosses the OCR window boundary.
internal sealed partial record PdfPageAnalysis(bool RequiresRaster, IReadOnlyList<ParsedSegment> Native)
{
    private static readonly NearestNeighbourWordExtractor Words = new(
        new NearestNeighbourWordExtractor.NearestNeighbourWordExtractorOptions { MaxDegreeOfParallelism = 1 });
    private static readonly DocstrumBoundingBoxes Blocks = new(
        new DocstrumBoundingBoxes.DocstrumBoundingBoxesOptions { MaxDegreeOfParallelism = 1 });

    [GeneratedRegex(@"(?<!\S)[^\p{L}\p{N}\s](?!\S)")]
    private static partial Regex IsolatedSymbol();

    [GeneratedRegex(@"^(?:fig(?:ure)?\.?|hình|図)\s*\d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FigureLabel();

    internal static PdfRect Bounds(PdfRectangle rect)
    {
        var corners = new[] { rect.BottomLeft, rect.BottomRight, rect.TopLeft, rect.TopRight };
        return new(corners.Min(p => p.X), corners.Min(p => p.Y), corners.Max(p => p.X), corners.Max(p => p.Y));
    }

    // PdfPig works in rotated display coordinates, PDF.js converts from unrotated PDF coordinates.
    internal static double[] SourceBox(Page page, PdfRect box)
    {
        var crop = page.CropBox.Bounds;
        return SourceBox(new(crop.Left, crop.Bottom, crop.Right, crop.Top), page.Rotation.Value, box);
    }

    internal static double[] SourceBox(PdfRect crop, int rotation, PdfRect box)
    {
        var (l, b, r, t) = box;
        return rotation switch
        {
            90 => [crop.Right - t, crop.Bottom + l, crop.Right - b, crop.Bottom + r],
            180 => [crop.Right - r, crop.Top - t, crop.Right - l, crop.Top - b],
            270 => [crop.Left + b, crop.Top - r, crop.Left + t, crop.Top - l],
            _ => [crop.Left + l, crop.Bottom + b, crop.Left + r, crop.Bottom + t]
        };
    }

    public static PdfPageAnalysis Read(Page page, PdfPageClassification classification,
        IngestionOptions limits, CancellationToken ct)
    {
        // Bound the neighbour search before constructing spatial indexes on dense pages.
        if (page.Letters.Count > 50_000) return new(true, []);
        var letters = page.Letters.Where(l =>
        {
            var r = Bounds(l.BoundingBox);
            return r.Left >= 0 && r.Right <= page.Width && r.Bottom >= 0 && r.Top <= page.Height;
        }).ToArray();
        var scan = classification.Route == PdfPageRoute.FullPageVisionOcr;
        if (!letters.Any(l => !string.IsNullOrWhiteSpace(l.Value)))
            return new(scan || page.Paths.Count != 0 || classification.ImageCoverageRatio > 0, []);

        ct.ThrowIfCancellationRequested();
        var words = Words.GetWords(letters).ToArray();
        ct.ThrowIfCancellationRequested();
        var sizes = letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).Select(l => l.PointSize).Order().ToArray();
        var medianSize = sizes[sizes.Length / 2];
        var blocks = Blocks.GetBlocks(words)
            .SelectMany(block => SeparateHeadings(block, medianSize, page.Height))
            .Where(b => b.Text.Length > 0 && b.Width > 0 && b.Height > 0).Distinct().ToArray();
        ct.ThrowIfCancellationRequested();
        if (blocks.Length == 0) return new(true, []);

        var visible = blocks.Sum(b => b.Text.Count(c => !char.IsWhiteSpace(c)));
        var isolated = blocks.Sum(b => IsolatedSymbol().Count(b.Text));
        var area = page.Width * page.Height;
        var density = blocks.Sum(b => b.Width * b.Height) / area;
        var noise = Math.Max(classification.NativeTextNoiseRatio, (double)isolated / Math.Max(1, visible));
        // Coverage describes the background, not the quality of its searchable overlay.
        // Reject clipped, tiny, severely overlapping or mostly symbolic overlays.
        var unreliable = noise >= limits.MaxNativeTextNoiseRatio || density > 1.1
            || visible < classification.NonWhitespaceChars * 0.9;
        if (scan && (unreliable || visible - isolated < limits.MinCleanNativeCharsPerPage || density < 0.002))
            return new(true, []);

        var ordered = GroupLabels(ReadingOrder(blocks, page.Width), page.Width);
        var segments = new List<ParsedSegment>();
        var pageBranch = new DocumentBranch($"page-{page.Number}", DocumentNodeType.Page,
            $"Page {page.Number}", new DocumentSourceMeta(Page: page.Number));
        var index = 0;
        DocumentBranch? heading = null;
        var lastColumn = 0;
        foreach (var (block, column) in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var box = block.Box;
            var meta = new DocumentSourceMeta(Page: page.Number,
                Bbox: SourceBox(page, box), ExtractionMethod: "pdf-layout");
            var caption = FigureLabel().IsMatch(block.Text);
            var table = block.Text.Contains('|') && block.Text.Contains("---", StringComparison.Ordinal);
            var type = caption ? DocumentNodeType.Figure : table ? DocumentNodeType.Table : DocumentNodeType.Section;
            index++;
            if (lastColumn != column) heading = null;
            lastColumn = column;
            if (block.Heading)
                heading = new($"heading-{index}", DocumentNodeType.Section, block.Text.Replace('\n', ' '), meta);
            var title = heading?.Title ?? $"Page {page.Number} · {type} {index}";
            var path = new List<DocumentBranch> { pageBranch };
            if (column > 0)
                path.Add(new($"column-{column}", DocumentNodeType.Section, $"Column {column}"));
            if (heading is not null) path.Add(heading);
            if (!block.Heading)
                path.Add(new($"block-{index}", type, $"{type} {index}", meta));
            var review = unreliable || block.Review || caption ||
                IsolatedSymbol().Count(block.Text) >= Math.Max(2, block.Text.Length * limits.MaxNativeTextNoiseRatio);
            segments.Add(new(block.Text, page.Number, title, NeedsReview: review, SourceMeta: meta, TreePath: path));
        }
        return new(false, segments);
    }

    private static IEnumerable<PdfContentBlock> SeparateHeadings(TextBlock block, double size, double height)
    {
        // Docstrum can join a large heading and its body, especially on sparse pages.
        var lines = block.TextLines;
        var start = 0;
        while (start < lines.Count)
        {
            var first = lines[start];
            var box = Bounds(first.BoundingBox);
            var isHeading = IsHeading(first) && box.Top > height * .08 && box.Bottom < height * .92;
            var end = start + 1;
            while (end < lines.Count)
            {
                var next = Bounds(lines[end].BoundingBox);
                if (isHeading != IsHeading(lines[end]) || box.Bottom - next.Top > size * 2) break;
                box = Union(box, next);
                end++;
            }
            var text = string.Join('\n', lines.Skip(start).Take(end - start).Select(line => line.Text));
            yield return new(TextNormalizer.Normalize(text), box, Heading: isHeading && text.Length <= 120);
            start = end;
        }

        bool IsHeading(TextLine line) => size > 0 && line.Text.Length <= 120 &&
            line.Words.SelectMany(w => w.Letters).FirstOrDefault()?.PointSize >= size * 1.35;
    }

    private static PdfRect Union(PdfRect first, PdfRect next)
        => new(Math.Min(first.Left, next.Left), Math.Min(first.Bottom, next.Bottom),
            Math.Max(first.Right, next.Right), Math.Max(first.Top, next.Top));

    [GeneratedRegex(@"^\(\d+[a-z]*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EquationNumber();

    // Labels inside a scanned diagram are evidence about the region, not a
    // decoded diagram. Keep the transcript together and request human review.
    private static IEnumerable<(PdfContentBlock Block, int Column)> GroupLabels(
        IEnumerable<(PdfContentBlock Block, int Column)> ordered, double width)
    {
        var items = ordered.ToArray();
        for (var i = 0; i < items.Length; i++)
        {
            var (first, column) = items[i];
            var figure = FigureLabel().IsMatch(first.Text) && first.Text.Length < 60;
            var end = i;
            var box = first.Box;
            while (end + 1 < items.Length && items[end + 1].Column == column)
            {
                var next = items[end + 1].Block;
                if (first.Heading)
                {
                    if (!next.Heading || next.Box.Top > box.Bottom || box.Bottom - next.Box.Top > first.Height
                        || Math.Abs(next.Box.Left - first.Box.Left) > width * .05 || end - i >= 3) break;
                }
                else if (figure)
                {
                    if (next.Text.Length > 32 || next.Width > width * .23 || FigureLabel().IsMatch(next.Text)
                        || next.Box.Top < box.Bottom - width * .1) break;
                }
                else if (end != i || !EquationNumber().IsMatch(next.Text)
                    || next.Box.Top < box.Bottom || next.Box.Left <= box.Right) break;
                box = Union(box, next.Box);
                end++;
            }
            if (end == i) yield return (first, column);
            else
            {
                var text = string.Join(figure || first.Heading ? "\n" : " ", items[i..(end + 1)].Select(b => b.Block.Text));
                yield return (new PdfContentBlock(text, box, Review: !first.Heading, Heading: first.Heading), column);
                i = end;
            }
        }
    }

    private static IEnumerable<(PdfContentBlock Block, int Column)> ReadingOrder(
        PdfContentBlock[] blocks, double width)
    {
        // Find a sustained gutter using body blocks. Short captions and spanning titles
        // should neither make a column by themselves nor mask the gutter.
        var body = blocks.Where(b => b.Width >= width * .18 && b.Width <= width * .62)
            .OrderBy(b => b.Box.Left).ToArray();
        var right = 0d;
        var gutter = 0d;
        var gap = 0d;
        for (var i = 0; i < body.Length; i++)
        {
            var left = body[i].Box.Left;
            var mid = (left + right) / 2;
            if (i >= 2 && body.Length - i >= 2 && mid >= width * .25 && mid <= width * .75 &&
                left - right > Math.Max(gap, width * .01))
            {
                gutter = mid;
                gap = left - right;
            }
            right = Math.Max(right, body[i].Box.Right);
        }

        var sorted = blocks.OrderByDescending(b => b.Box.Top).ThenBy(b => b.Box.Left);
        if (gutter == 0)
        {
            foreach (var block in sorted) yield return (block, 0);
            yield break;
        }

        var columns = new List<PdfContentBlock>[2] { new(), new() };
        foreach (var block in sorted)
        {
            if (block.Box.Left < gutter && block.Box.Right > gutter)
            {
                foreach (var item in FlushColumns()) yield return item;
                yield return (block, 0);
            }
            else columns[block.Box.Left >= gutter ? 1 : 0].Add(block);
        }
        foreach (var item in FlushColumns()) yield return item;

        IEnumerable<(PdfContentBlock, int)> FlushColumns()
        {
            for (var i = 0; i < columns.Length; i++)
            {
                foreach (var b in columns[i]) yield return (b, i + 1);
                columns[i].Clear();
            }
        }
    }
}
