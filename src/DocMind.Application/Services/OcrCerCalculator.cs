using System.Text.RegularExpressions;

namespace DocMind.Application.Services;

/// <summary>
/// Deterministic normalized Character Error Rate (CER) calculator using O(min(m, n)) Levenshtein distance
/// for closed-loop OCR quality tracking and golden dataset regression benchmarking.
/// </summary>
public static partial class OcrCerCalculator
{
    private const int MaxComparedChars = 8_192;

    public static double ComputeCer(string? expectedText, string? originalText)
    {
        var expected = NormalizeForComparison(expectedText);
        var original = NormalizeForComparison(originalText);

        if (expected.Length == 0 && original.Length == 0)
            return 0.0;
        if (expected.Length == 0 || original.Length == 0)
            return 1.0;

        if (string.Equals(expected, original, StringComparison.Ordinal))
            return 0.0;

        var distance = LevenshteinDistance(expected, original);
        var cer = (double)distance / expected.Length;
        return Math.Round(Math.Clamp(cer, 0.0, 1.0), 4);
    }

    private static string NormalizeForComparison(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;
        var nfc = TextNormalizer.Normalize(input);
        var collapsed = WhitespaceRunRegex().Replace(nfc, " ").Trim();
        return collapsed.Length > MaxComparedChars ? collapsed[..MaxComparedChars] : collapsed;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        // Keep the shorter string in the inner DP array to cap memory at O(min(m, n)).
        if (a.Length < b.Length)
            (a, b) = (b, a);

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            prev[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            var ca = a[i - 1];
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = ca == b[j - 1] ? 0 : 1;
                var del = prev[j] + 1;
                var ins = curr[j - 1] + 1;
                var sub = prev[j - 1] + cost;
                curr[j] = Math.Min(Math.Min(del, ins), sub);
            }
            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRunRegex();
}
