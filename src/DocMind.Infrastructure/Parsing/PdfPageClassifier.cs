using System.Text;

namespace DocMind.Infrastructure.Parsing;

public enum PdfPageRoute
{
    NativeTextOnly,
    HybridNativeAndFigures,
    FullPageVisionOcr
}

public readonly record struct PdfRect(double Left, double Bottom, double Right, double Top);

public sealed record PdfPageClassification(
    PdfPageRoute Route,
    double ImageCoverageRatio,
    double NativeTextNoiseRatio,
    int NonWhitespaceChars);

public static class PdfPageClassifier
{
    public static PdfPageClassification Classify(
        string? nativeText,
        double pageWidth,
        double pageHeight,
        IReadOnlyList<PdfRect> imageRects,
        int validFigureCount,
        double scanCoverageThreshold = 0.85,
        int minCleanChars = 40,
        double maxNoiseRatio = 0.18)
    {
        ValidateThresholds(scanCoverageThreshold, minCleanChars, maxNoiseRatio);
        var coverage = ComputeUnionCoverageRatio(pageWidth, pageHeight, imageRects);
        var (total, noise) = AnalyzeText(nativeText);
        var noiseRatio = total == 0 ? 1 : (double)noise / total;
        if (coverage >= scanCoverageThreshold
            || (coverage >= 0.20 && total - noise < minCleanChars)
            || (coverage >= 0.45 && noiseRatio >= maxNoiseRatio))
            return new(PdfPageRoute.FullPageVisionOcr, coverage, noiseRatio, total);

        var route = validFigureCount > 0 ? PdfPageRoute.HybridNativeAndFigures : PdfPageRoute.NativeTextOnly;
        return new(route, coverage, noiseRatio, total);
    }

    internal static void ValidateThresholds(double scanCoverageThreshold, int minCleanChars, double maxNoiseRatio)
    {
        if (minCleanChars < 1 || !double.IsFinite(scanCoverageThreshold) || scanCoverageThreshold is <= 0 or > 1
            || !double.IsFinite(maxNoiseRatio) || maxNoiseRatio is <= 0 or > 1)
            throw new InvalidOperationException("Adaptive PDF thresholds require positive character and ratio bounds.");
    }

    public static double ComputeUnionCoverageRatio(double pageWidth, double pageHeight, IReadOnlyList<PdfRect> rects)
    {
        if (!double.IsFinite(pageWidth) || !double.IsFinite(pageHeight) || pageWidth <= 0 || pageHeight <= 0)
            return 0;

        var edges = new List<VerticalEdge>();
        foreach (var rect in rects)
        {
            if (!double.IsFinite(rect.Left) || !double.IsFinite(rect.Right) ||
                !double.IsFinite(rect.Bottom) || !double.IsFinite(rect.Top)) continue;

            var left = Math.Clamp(Math.Min(rect.Left, rect.Right) / pageWidth, 0, 1);
            var right = Math.Clamp(Math.Max(rect.Left, rect.Right) / pageWidth, 0, 1);
            var bottom = Math.Clamp(Math.Min(rect.Bottom, rect.Top) / pageHeight, 0, 1);
            var top = Math.Clamp(Math.Max(rect.Bottom, rect.Top) / pageHeight, 0, 1);
            if (left >= right || bottom >= top) continue;

            edges.Add(new(left, bottom, top, 1));
            edges.Add(new(right, bottom, top, -1));
        }
        if (edges.Count == 0) return 0;

        // Sweep the vertical edges across the page. Track the union of active y intervals.
        var y = edges.SelectMany(edge => new[] { edge.Bottom, edge.Top }).Distinct().Order().ToArray();
        var coverage = new IntervalCoverage(y);
        edges.Sort(static (a, b) => a.X.CompareTo(b.X));
        double area = 0, lastX = 0;
        foreach (var edge in edges)
        {
            area += (edge.X - lastX) * coverage.Length;
            coverage.Update(Array.BinarySearch(y, edge.Bottom), Array.BinarySearch(y, edge.Top), edge.Delta);
            lastX = edge.X;
        }
        return Math.Clamp(area, 0, 1);
    }

    private static (int Total, int Noise) AnalyzeText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return (0, 0);
        int total = 0, noise = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            total++;
            if (Rune.IsControl(rune) || rune.Value is '\uFFFD' or '~' or '¢' or '¬' or '¦' or '¤' or '¯' or '¸')
                noise++;
        }
        return (total, noise);
    }

    private readonly record struct VerticalEdge(double X, double Bottom, double Top, int Delta);

    private sealed class IntervalCoverage(double[] positions)
    {
        private readonly int[] _counts = new int[positions.Length * 4];
        private readonly double[] _lengths = new double[positions.Length * 4];

        public double Length => _lengths[1];

        public void Update(int from, int to, int delta) => Update(1, 0, positions.Length - 1, from, to, delta);

        private void Update(int node, int left, int right, int from, int to, int delta)
        {
            if (from <= left && right <= to)
                _counts[node] += delta;
            else
            {
                var middle = (left + right) / 2;
                if (from < middle) Update(node * 2, left, middle, from, to, delta);
                if (to > middle) Update(node * 2 + 1, middle, right, from, to, delta);
            }

            if (_counts[node] > 0)
                _lengths[node] = positions[right] - positions[left];
            else
                _lengths[node] = right - left == 1 ? 0 : _lengths[node * 2] + _lengths[node * 2 + 1];
        }
    }
}
