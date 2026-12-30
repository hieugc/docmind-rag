using System.Text;
using System.Text.RegularExpressions;

namespace DocMind.Application.Services;

public static partial class TextNormalizer
{
    [GeneratedRegex(@"[\u200B-\u200D\uFEFF]")]
    private static partial Regex ZeroWidthRegex();

    [GeneratedRegex(@"[ \t]+\n")]
    private static partial Regex TrailingSpaceRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExcessNewlinesRegex();

    public static string StripNul(string? input)
        => input?.Replace("\0", string.Empty, StringComparison.Ordinal) ?? string.Empty;

    public static string Normalize(string? input)
    {
        input = StripNul(input);
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var text = input.Normalize(NormalizationForm.FormC);
        text = ZeroWidthRegex().Replace(text, string.Empty);
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        text = TrailingSpaceRegex().Replace(text, "\n");
        text = ExcessNewlinesRegex().Replace(text, "\n\n");
        return text.Trim();
    }
}
