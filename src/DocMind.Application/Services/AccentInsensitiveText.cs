using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DocMind.Application.Services;

public static partial class AccentInsensitiveText
{
    public static bool HasCjk(string query) => query.EnumerateRunes().Any(r => r.Value is
        >= 0x3040 and <= 0x30ff or >= 0x3400 and <= 0x9fff or >= 0xac00 and <= 0xd7af or >= 0x20000 and <= 0x323af);

    public static string[] CjkTerms(string query)
        => query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim('。', '！', '？', '、', '?', '!', ','))
            .Where(part => part.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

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
