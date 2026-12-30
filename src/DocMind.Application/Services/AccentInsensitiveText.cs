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
        // Vietnamese conservative unaccented fillers (exclude ambiguous content nouns like bao/co/do/de/vi/ma/tai/duoc)
        "ai", "biet", "cac", "cho", "cua", "cung", "da", "dang", "dau", "gi", "giup", "hay",
        "hoac", "hoi", "khi", "khong", "la", "long", "minh", "nao", "nay", "neu", "nhu", "nhung",
        "qua", "sao", "sau", "se", "theo", "thi", "toi", "trong", "truoc", "va", "vao", "ve",
        "voi", "vui", "xin"
    };

    public static bool IsCjkRune(Rune r) => r.Value is
        >= 0x3040 and <= 0x30ff or >= 0x3400 and <= 0x9fff or >= 0xac00 and <= 0xd7af or >= 0x20000 and <= 0x323af;

    public static bool HasCjk(string query) => query.EnumerateRunes().Any(IsCjkRune);

    public static string[] CjkTerms(string query)
        => query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim('。', '！', '？', '、', '?', '!', ','))
            .Where(part => part.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Extracts distinct CJK 2-character bigrams from contiguous CJK runs for fallback lexical recall
    /// when literal unspaced CJK ILIKE returns zero hits.
    /// </summary>
    public static string[] CjkBigrams(string query, int maxBigrams = 12)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var run = new List<Rune>();

        void FlushRun()
        {
            if (run.Count >= 2)
            {
                for (var i = 0; i < run.Count - 1 && result.Count < maxBigrams; i++)
                {
                    var bigram = run[i].ToString() + run[i + 1].ToString();
                    if (seen.Add(bigram))
                        result.Add(bigram);
                }
            }
            run.Clear();
        }

        foreach (var rune in query.EnumerateRunes())
        {
            if (IsCjkRune(rune))
                run.Add(rune);
            else
                FlushRun();
            if (result.Count >= maxBigrams) break;
        }
        if (result.Count < maxBigrams) FlushRun();
        return result.ToArray();
    }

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
