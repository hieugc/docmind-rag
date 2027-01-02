using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;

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
    public const string ValidatorVersion = "v5";

    internal static OcrResult Assess(OcrResult result, string? regionType, double threshold, bool ignoreScalarConfidence = false)
    {
        var ignoreScalar = ignoreScalarConfidence || IsFullPageRegion(regionType);
        return Apply(result, Validate(result.MarkdownText, regionType, result.Confidence, threshold, ignoreScalar, result.IsTruncated),
            threshold, ignoreScalar);
    }

    internal static OcrResult Apply(OcrResult result, OcrValidationResult check, double threshold, bool ignoreScalarConfidence = false)
    {
        var ignoreScalar = ignoreScalarConfidence;
        var verified = result.AmountVerified && check.FailureReason == OcrAmountReview.Unverified;
        var confidenceNeedsReview = !ignoreScalar && check.AdjustedConfidence < threshold;
        return result with
        {
            Confidence = check.AdjustedConfidence,
            ForceNeedsReview = result.ForceNeedsReview || confidenceNeedsReview || (check.ForceNeedsReview && !verified),
            ValidationWarning = result.ValidationWarning ?? (verified ? null : check.FailureReason),
            Warning = result.Warning ?? (check.IsValid ? null : check.FailureReason)
        };
    }

    internal static string IndexText(OcrResult result) =>
        result.ForceNeedsReview && !result.AmountVerified ? OcrAmountReview.Mask(result.MarkdownText) : result.MarkdownText;

    public static OcrValidationResult Validate(
        string? markdown,
        string? regionType,
        double rawConfidence,
        double needsReviewThreshold,
        bool ignoreScalarConfidence = false,
        bool isTruncated = false)
    {
        var ignoreScalar = ignoreScalarConfidence || IsFullPageRegion(regionType);
        var clamped = Math.Clamp(rawConfidence, 0, 1);
        var downgraded = Math.Min(clamped, Math.Max(0.1, needsReviewThreshold - 0.15));

        if (isTruncated)
            return new(false, "TruncatedOutput", downgraded, true);

        if (string.IsNullOrWhiteSpace(markdown))
            return new(false, "EmptyOutput", 0, true);

        var trimmed = markdown.Trim();
        if (trimmed.Length < 220 && RefusalRegex().IsMatch(trimmed))
            return new(false, "RefusalBoilerplate", downgraded, true);

        if (HasRepetitionLoop(trimmed, regionType))
            return new(false, "RepetitionLoop", downgraded, true);

        var checkTables = string.Equals(regionType, "table", StringComparison.OrdinalIgnoreCase)
            || IsFullPageRegion(regionType)
            || trimmed.Contains("<table", StringComparison.OrdinalIgnoreCase);
        if (checkTables && DetectTableDefect(trimmed) is { } tableFailure)
            return new(false, tableFailure, downgraded, true);

        var checkFormula = string.Equals(regionType, "isolate_formula", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("$$", StringComparison.Ordinal)
            || trimmed.Contains("\\begin{", StringComparison.Ordinal);
        if (checkFormula && HasUnbalancedFormula(trimmed))
            return new(false, "UnbalancedFormula", downgraded, true);

        if (OcrAmountReview.Required(trimmed))
            return new(true, OcrAmountReview.Unverified, clamped, true);

        return new(true, null, clamped, !ignoreScalar && clamped < needsReviewThreshold);
    }

    private static bool IsFullPageRegion(string? regionType)
        => string.Equals(regionType, "full_page", StringComparison.OrdinalIgnoreCase);

    private static bool HasRepetitionLoop(string text, string? regionType)
    {
        var proseText = text;
        if (text.Contains("<table", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(regionType, "table", StringComparison.OrdinalIgnoreCase))
                return HasHtmlTableRepetitionLoop(text);

            // Evaluate embedded HTML tables (e.g., fullpage_v2 tax/contract forms) semantically at the <tr>
            // level so blank placeholder rows (<tr><td>&nbsp;</td>...</tr>) do not trip prose line streaks,
            // then inspect only the surrounding non-table prose below.
            var tableBlocks = HtmlTableBlockRegex().Matches(text);
            foreach (Match block in tableBlocks)
            {
                if (HasHtmlTableRepetitionLoop(block.Value))
                    return true;
            }
            if (tableBlocks.Count > 0)
                proseText = HtmlTableBlockRegex().Replace(text, "\n");
        }

        var lines = proseText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length >= 10
                && line.Count(char.IsLetterOrDigit) >= 2
                && !TableDividerRegex().IsMatch(line)
                && !HtmlTagOnlyRegex().IsMatch(line))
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

        foreach (var line in proseText.Split('\n'))
        {
            if (line.Length >= 60 && InlineLoopRegex().IsMatch(line))
                return true;
        }

        return false;
    }

    private static bool HasHtmlTableRepetitionLoop(string html)
    {
        // Evaluate HTML table repetition at the semantic <tr> row level, ignoring empty/checkbox/currency placeholder rows
        // common in tax forms (e.g., IRS Form 1040) so valid dense forms are not false-flagged.
        var rows = new List<string>();
        foreach (Match match in HtmlTrBlockRegex().Matches(html))
        {
            var stripped = HtmlAnyTagRegex().Replace(match.Value, " ");
            stripped = stripped.Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase);
            stripped = WhitespaceRunRegex().Replace(stripped, " ").Trim();
            var letterOrDigitCount = stripped.Count(char.IsLetterOrDigit);
            if (letterOrDigitCount < 15) continue;
            rows.Add(stripped);
            if (stripped.Length >= 60 && InlineLoopRegex().IsMatch(stripped))
                return true;
        }

        var streak = 1;
        for (var i = 1; i < rows.Count; i++)
        {
            if (string.Equals(rows[i], rows[i - 1], StringComparison.OrdinalIgnoreCase))
            {
                streak++;
                if (streak >= 5) return true;
            }
            else
            {
                streak = 1;
            }
        }

        if (rows.Count >= 8)
        {
            var topCount = rows.GroupBy(r => r, StringComparer.OrdinalIgnoreCase).Max(g => g.Count());
            if (topCount >= Math.Max(6, (int)Math.Ceiling(rows.Count * 0.6)))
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

    [GeneratedRegex(@"<table\b[^>]*>[\s\S]*?</table>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTableBlockRegex();

    [GeneratedRegex(@"<tr\b[^>]*>[\s\S]*?</tr>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTrBlockRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlAnyTagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRunRegex();

    [GeneratedRegex(@"\\end\{[^}]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex LatexEndRegex();
}
