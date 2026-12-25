using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DocMind.Application.Services;

public static partial class AccentInsensitiveText
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        // English conservative function & question words
        "a", "an", "and", "are", "as", "at", "be", "been", "being", "by", "can", "could", "did", "do",
        "does", "for", "from", "had", "has", "have", "how", "i", "in", "into", "is", "it", "its", "me",
        "my", "of", "on", "or", "our", "please", "should", "tell", "that", "the", "their", "there", "these",
        "this", "those", "to", "us", "was", "we", "were", "what", "when", "where", "which", "who", "whom",
        "whose", "why", "will", "with", "would", "you", "your",
        // Vietnamese conservative unaccented fillers (exclude ambiguous content syllables like bao/co/do/de/vi)
        "ai", "biet", "cac", "cho", "cua", "cung", "da", "dang", "dau", "duoc", "gi", "giup", "hay",
        "hoac", "hoi", "khi", "khong", "la", "long", "ma", "minh", "nao", "nay", "neu", "nhu", "nhung",
        "qua", "sao", "sau", "se", "tai", "theo", "thi", "toi", "trong", "truoc", "va", "vao", "ve",
        "voi", "vui", "xin"
    };

    public static bool HasCjk(string query) => query.EnumerateRunes().Any(r => r.Value is
        >= 0x3040 and <= 0x30ff or >= 0x3400 and <= 0x9fff or >= 0xac00 and <= 0xd7af or >= 0x20000 and <= 0x323af);

    public static string[] CjkTerms(string query)
        => query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim('。', '！', '？', '、', '?', '!', ','))
            .Where(part => part.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    public static string Fold(string value)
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

        return normalized.ToString();
    }

    public static string[] Terms(string value)
        => Word().Matches(Fold(value)).Select(match => match.Value).ToArray();

    public static string[] ExtractQueryTerms(string query, int maxTerms = 16)
    {
        var folded = Fold(query);
        var stripped = VietnameseFillerPhrases().Replace(folded, " ");
        var raw = Word().Matches(folded).Select(m => m.Value).Distinct(StringComparer.Ordinal).ToArray();
        if (raw.Length == 0) return [];

        var phraseTokens = Word().Matches(stripped).Select(m => m.Value).Distinct(StringComparer.Ordinal).ToArray();
        var filtered = (phraseTokens.Length > 0 ? phraseTokens : raw)
            .Where(term => term.Any(char.IsDigit) || !StopWords.Contains(term))
            .Take(Math.Max(1, maxTerms))
            .ToArray();

        return filtered.Length > 0 ? filtered : raw.Take(Math.Max(1, maxTerms)).ToArray();
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"\b(?:cho\s+toi\s+biet|cho\s+hoi|la\s+bao\s+nhieu|la\s+bao\s+lau|bao\s+nhieu|bao\s+lau|nhu\s+the\s+nao|the\s+nao|vui\s+long)\b", RegexOptions.CultureInvariant)]
    private static partial Regex VietnameseFillerPhrases();
}
