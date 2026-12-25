using System.Text.RegularExpressions;

namespace DocMind.Application.Services;

public sealed record OcrValidationResult(
    bool IsValid,
    string? FailureReason,
    double AdjustedConfidence,
    bool ForceNeedsReview);

/// <summary>
/// Deterministic post-OCR quality checks catching repetition loops, malformed HTML/Markdown tables,
/// unbalanced LaTeX formulas, and refusal boilerplate even when a VLM reports high self-confidence.
/// </summary>
public static partial class OcrQualityValidator
{
    public const string ValidatorVersion = "v1";

    public static OcrValidationResult Validate(
        string? markdown,
        string? regionType,
        double rawConfidence,
        double needsReviewThreshold)
    {
        var clamped = Math.Clamp(rawConfidence, 0, 1);
        var downgraded = Math.Min(clamped, Math.Max(0.1, needsReviewThreshold - 0.15));

        if (string.IsNullOrWhiteSpace(markdown))
            return new(false, "EmptyOutput", 0, true);

        var trimmed = markdown.Trim();
        if (trimmed.Length < 220 && RefusalRegex().IsMatch(trimmed))
            return new(false, "RefusalBoilerplate", downgraded, true);

        if (HasRepetitionLoop(trimmed))
            return new(false, "RepetitionLoop", downgraded, true);

        if (string.Equals(regionType, "table", StringComparison.OrdinalIgnoreCase)
            && DetectTableDefect(trimmed) is { } tableFailure)
            return new(false, tableFailure, downgraded, true);

        if (string.Equals(regionType, "isolate_formula", StringComparison.OrdinalIgnoreCase)
            && HasUnbalancedFormula(trimmed))
            return new(false, "UnbalancedFormula", downgraded, true);

        return new(true, null, clamped, clamped < needsReviewThreshold);
    }

    private static bool HasRepetitionLoop(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length >= 10 && !TableDividerRegex().IsMatch(line) && !HtmlTagOnlyRegex().IsMatch(line))
            .ToArray();

        var streak = 1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (string.Equals(lines[i], lines[i - 1], StringComparison.OrdinalIgnoreCase))
            {
                streak++;
                if (streak >= 4) return true;
            }
            else
            {
                streak = 1;
            }
        }

        if (lines.Length >= 8)
        {
            var topCount = lines.GroupBy(l => l, StringComparer.OrdinalIgnoreCase).Max(g => g.Count());
            if (topCount >= Math.Max(5, (int)Math.Ceiling(lines.Length * 0.5)))
                return true;
        }

        foreach (var line in text.Split('\n'))
        {
            if (line.Length >= 60 && InlineLoopRegex().IsMatch(line))
                return true;
        }

        return false;
    }

    private static string? DetectTableDefect(string text)
    {
        if (text.Contains("<table", StringComparison.OrdinalIgnoreCase))
        {
            var tableOpen = HtmlTableOpen().Matches(text).Count;
            var tableClose = HtmlTableClose().Matches(text).Count;
            var trOpen = HtmlTrOpen().Matches(text).Count;
            var trClose = HtmlTrClose().Matches(text).Count;
            var cells = HtmlCellOpen().Matches(text).Count;
            if (tableOpen == 0 || tableOpen != tableClose || trOpen != trClose || cells == 0)
                return "MalformedHtmlTable";
            return null;
        }

        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            if (!lines[i].Contains('|') || !TableDividerRegex().IsMatch(lines[i + 1])) continue;
            var headerCols = CountPipeColumns(lines[i]);
            if (headerCols < 2) continue;

            var dataRows = new List<int>();
            for (var r = i + 2; r < lines.Length && lines[r].Contains('|'); r++)
                dataRows.Add(CountPipeColumns(lines[r]));

            if (dataRows.Count >= 3)
            {
                var badRows = dataRows.Count(cols => Math.Abs(cols - headerCols) >= 2);
                if (badRows > dataRows.Count * 0.4)
                    return "MalformedMarkdownTable";
            }
            break;
        }

        return null;
    }

    private static int CountPipeColumns(string row)
    {
        var trimmed = row.Trim().Trim('|');
        return trimmed.Length == 0 ? 0 : trimmed.Split('|').Length;
    }

    private static bool HasUnbalancedFormula(string text)
    {
        var unescaped = EscapedDollarRegex().Replace(text, "");
        var displayDelimiters = DisplayMathRegex().Matches(unescaped).Count;
        if (displayDelimiters > 0 && displayDelimiters % 2 != 0)
            return true;

        var begins = LatexBeginRegex().Matches(text).Count;
        var ends = LatexEndRegex().Matches(text).Count;
        return begins != ends;
    }

    [GeneratedRegex(@"\b(?:i am unable to|i cannot|i can't|sorry,\s+i\s+(?:cannot|can't|am unable)|unable to transcribe|cannot transcribe)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RefusalRegex();

    [GeneratedRegex(@"^\|?(?:\s*:?-{2,}:?\s*\|)+\s*:?-{2,}:?\s*\|?$", RegexOptions.CultureInvariant)]
    private static partial Regex TableDividerRegex();

    [GeneratedRegex(@"^</?(?:table|thead|tbody|tr|th|td)\b[^>]*>$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagOnlyRegex();

    [GeneratedRegex(@"(\b\S+(?:\s+\S+){2,6})\s+(?:\1\s+){3,}\1\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InlineLoopRegex();

    [GeneratedRegex(@"<table\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTableOpen();

    [GeneratedRegex(@"</table>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTableClose();

    [GeneratedRegex(@"<tr\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTrOpen();

    [GeneratedRegex(@"</tr>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTrClose();

    [GeneratedRegex(@"<(?:td|th)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlCellOpen();

    [GeneratedRegex(@"\\\$", RegexOptions.CultureInvariant)]
    private static partial Regex EscapedDollarRegex();

    [GeneratedRegex(@"\$\$", RegexOptions.CultureInvariant)]
    private static partial Regex DisplayMathRegex();

    [GeneratedRegex(@"\\begin\{[^}]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex LatexBeginRegex();

    [GeneratedRegex(@"\\end\{[^}]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex LatexEndRegex();
}
