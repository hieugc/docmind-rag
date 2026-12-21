using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DocMind.Application.Services;

public static partial class AccentInsensitiveText
{
    public static string[] Terms(string value)
    {
        var normalized = new StringBuilder(value.Length);
        foreach (var rune in value.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            if (rune.Value is 'đ' or 'Đ')
            {
                normalized.Append('d');
                continue;
            }

            normalized.Append(Rune.ToLowerInvariant(rune).ToString());
        }

        return Word().Matches(normalized.ToString()).Select(match => match.Value).ToArray();
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}
