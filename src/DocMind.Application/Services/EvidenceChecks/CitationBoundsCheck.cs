using System.Globalization;
using System.Text.RegularExpressions;

namespace DocMind.Application.Services.EvidenceChecks;

/// <summary>
/// Post-generation atomic check validating citation bounds (<c>[1..N]</c>).
/// </summary>
public static partial class CitationBoundsCheck
{
    public static int[] ExtractValidIndices(string claim, int maxCitation)
        => CitationMarkerRegex().Matches(claim)
            .Cast<Match>()
            .Select(m => int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) ? idx : -1)
            .Where(idx => idx >= 1 && idx <= maxCitation)
            .Distinct()
            .ToArray();

    [GeneratedRegex(@"\[(\d{1,3})\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationMarkerRegex();
}
