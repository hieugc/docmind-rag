using System.Globalization;
using System.Text.RegularExpressions;
using DocMind.Domain.Models;

namespace DocMind.Application.Services.EvidenceChecks;

/// <summary>
/// Pure Tier-4 formal syntax helpers shared by atomic checks (numbers, currency symbols, ISO dates,
/// page references, and formal identifier codes). Contains zero natural-language keyword blocklists.
/// </summary>
internal static partial class EvidenceCheckSyntax
{
    public static int? ExtractRequestedPage(string query)
    {
        var match = RequestedPageRegex().Match(query);
        if (!match.Success) return null;
        var raw = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var page) ? page : null;
    }

    public static string[] ExtractExplicitIsoDates(string query)
    {
        var matches = IsoDateRegex().Matches(query);
        if (matches.Count == 0) return [];
        return matches.Cast<Match>().Select(m => m.Value).Distinct(StringComparer.Ordinal).ToArray();
    }

    public static string[] ExtractExplicitCodes(string query)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string raw)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || IsoDateRegex().IsMatch(trimmed)) return;
            if (trimmed.Length == 4 && int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var yr)
                && yr is >= 1900 and <= 2099)
                return;
            if (seen.Add(trimmed))
                results.Add(trimmed);
        }

        foreach (Match m in HyphenatedCodeRegex().Matches(query)) Add(m.Value);
        foreach (Match m in AlphanumericCodeRegex().Matches(query)) Add(m.Value);
        foreach (Match m in BareNumericCodeRegex().Matches(query))
        {
            var after = m.Index + m.Length < query.Length ? query[m.Index + m.Length] : ' ';
            if (after is '%' or ',' or '.') continue;
            var beforeSlice = query[..m.Index].TrimEnd();
            if (PagePrefixTailRegex().IsMatch(beforeSlice)) continue;
            if (CurrencyTailRegex().IsMatch(query[(m.Index + m.Length)..])) continue;
            Add(m.Value);
        }

        return results.ToArray();
    }

    public static bool ContainsCodeWithBoundary(string content, string code)
    {
        for (var idx = 0; idx < content.Length;)
        {
            var found = content.IndexOf(code, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return false;
            var beforeOk = found == 0 || !char.IsLetterOrDigit(content[found - 1]);
            var end = found + code.Length;
            var afterOk = end >= content.Length || !char.IsLetterOrDigit(content[end]);
            if (beforeOk && afterOk) return true;
            idx = found + 1;
        }
        return false;
    }

    public static (RetrievalResult Hit, string Currency, decimal Amount, string RawLabel)? FindVerifiedCurrencyAmount(
        RetrievalResult[] hits, string code)
    {
        foreach (var hit in hits)
        {
            if (hit.NeedsReview) continue;
            var effectiveText = OcrAmountReview.Mask(hit.Content, forCalculation: true);
            var lines = effectiveText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines.Where(l => ContainsCodeWithBoundary(l, code)))
            {
                if (TryFindCurrencyAmount(line, out var currency, out var amt, out var raw))
                    return (hit, currency, amt, raw);
            }
            if (TryFindCurrencyAmount(effectiveText, out var wholeCurrency, out var wholeAmt, out var wholeRaw))
                return (hit, wholeCurrency, wholeAmt, wholeRaw);
        }
        return null;
    }

    public static HashSet<decimal> ExtractPercentages(string text)
    {
        var values = new HashSet<decimal>();
        foreach (Match m in PercentageRegex().Matches(text))
        {
            var raw = m.Groups[1].Value.Replace(',', '.');
            if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var val))
                values.Add(val);
        }
        return values;
    }

    public static List<(string Currency, decimal Value)> ExtractCurrencyValues(string text)
    {
        var list = new List<(string Currency, decimal Value)>();
        foreach (Match match in CurrencyAmountRegex().Matches(text))
        {
            if (TryExtractCurrencyMatch(match, out var amount, out var currency, out _))
                list.Add((currency, amount));
        }
        foreach (Match match in SplitTableCurrencyRegex().Matches(text))
        {
            if (TryParseNormalizedAmount(match.Groups[1].Value, out var amount) && amount > 0)
                list.Add((NormalizeCurrencySymbol(match.Groups[2].Value), amount));
        }
        return list;
    }

    public static List<decimal> ExtractBareNumbers(string text)
    {
        var list = new List<decimal>();
        foreach (Match m in BareNumberRegex().Matches(text))
        {
            if (TryParseNormalizedAmount(m.Value, out var val))
                list.Add(val);
        }
        return list;
    }

    public static bool TryFindCurrencyAmount(string text, out string currency, out decimal amount, out string rawLabel)
    {
        foreach (Match match in CurrencyAmountRegex().Matches(text))
        {
            if (TryExtractCurrencyMatch(match, out amount, out currency, out rawLabel))
                return true;
        }
        foreach (Match match in SplitTableCurrencyRegex().Matches(text))
        {
            var numericPart = match.Groups[1].Value;
            currency = NormalizeCurrencySymbol(match.Groups[2].Value);
            if (TryParseNormalizedAmount(numericPart, out amount) && amount > 0)
            {
                rawLabel = $"{numericPart} {currency}";
                return true;
            }
        }
        currency = string.Empty;
        amount = 0;
        rawLabel = string.Empty;
        return false;
    }

    public static bool TryParseNormalizedAmount(string raw, out decimal value)
    {
        var cleaned = raw.Replace(" ", "", StringComparison.Ordinal).Replace("\u00A0", "", StringComparison.Ordinal);
        if (cleaned.Contains('.') && cleaned.Contains(','))
        {
            var lastDot = cleaned.LastIndexOf('.');
            var lastComma = cleaned.LastIndexOf(',');
            cleaned = lastComma > lastDot
                ? cleaned.Replace(".", "", StringComparison.Ordinal).Replace(',', '.')
                : cleaned.Replace(",", "", StringComparison.Ordinal);
        }
        else if (cleaned.Count(c => c == '.') > 1 || (cleaned.Contains('.') && cleaned.Split('.')[^1].Length == 3))
        {
            cleaned = cleaned.Replace(".", "", StringComparison.Ordinal);
        }
        else if (cleaned.Count(c => c == ',') > 1 || (cleaned.Contains(',') && cleaned.Split(',')[^1].Length == 3))
        {
            cleaned = cleaned.Replace(",", "", StringComparison.Ordinal);
        }
        else
        {
            cleaned = cleaned.Replace(',', '.');
        }
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }

    public static EvidenceLocation ToLocation(RetrievalResult hit, int? version)
        => new(
            DocumentId: hit.DocumentId,
            DocumentVersion: version,
            FileName: hit.FileName,
            ChunkId: hit.ChunkId,
            Page: hit.PageNumber ?? hit.SourceMeta?.Page,
            RegionType: hit.SourceMeta?.RegionType,
            Row: hit.SourceMeta?.RowStart,
            Sheet: hit.SourceMeta?.Sheet);

    private static bool TryExtractCurrencyMatch(Match match, out decimal amount, out string currency, out string rawLabel)
    {
        if (match.Groups[1].Success)
        {
            currency = NormalizeCurrencySymbol(match.Groups[2].Value);
            if (TryParseNormalizedAmount(match.Groups[1].Value, out amount) && amount > 0)
            {
                rawLabel = match.Value.Trim();
                return true;
            }
        }
        else if (match.Groups[4].Success)
        {
            currency = NormalizeCurrencySymbol(match.Groups[3].Value);
            if (TryParseNormalizedAmount(match.Groups[4].Value, out amount) && amount > 0)
            {
                rawLabel = match.Value.Trim();
                return true;
            }
        }
        amount = 0;
        currency = string.Empty;
        rawLabel = string.Empty;
        return false;
    }

    private static string NormalizeCurrencySymbol(string raw) => raw.Trim().ToUpperInvariant() switch
    {
        "$" => "USD",
        "€" => "EUR",
        "£" => "GBP",
        "¥" => "JPY",
        "₩" => "KRW",
        "Đ" or "₫" or "VNĐ" => "VND",
        var other => other
    };

    [GeneratedRegex(@"(?:trang|page|p\.)\s*(\d{1,5})\b|(\d{1,5})\s*(?:ページ|頁)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RequestedPageRegex();

    [GeneratedRegex(@"\b(?:19|20)\d{2}-\d{2}-\d{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"\b(?!(?:19|20)\d{2}-\d{2}-\d{2}\b)[A-Za-z]{1,12}-[A-Za-z0-9][A-Za-z0-9-]{0,20}\b", RegexOptions.CultureInvariant)]
    private static partial Regex HyphenatedCodeRegex();

    [GeneratedRegex(@"\b(?=[A-Za-z0-9]{3,20}\b)(?!(?:19|20)\d{2}\b)(?!(?:10|20|30|40|50|60|70|80|90|100)?(?:km|kg|mg|ml|mm|cm|kw|mw|gb|mb|kb|hz|ms|px|pt)\b)[A-Z]{1,8}\d{2,10}[A-Z0-9]{0,6}\b", RegexOptions.CultureInvariant)]
    private static partial Regex AlphanumericCodeRegex();

    [GeneratedRegex(@"(?<![\d.,-])\b\d{5,13}\b(?![\d.,-])", RegexOptions.CultureInvariant)]
    private static partial Regex BareNumericCodeRegex();

    [GeneratedRegex(@"(?:trang|page|p\.)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PagePrefixTailRegex();

    [GeneratedRegex(@"^\s*(?:VND|VNĐ|USD|EUR|CHF|AUD|CAD|JPY|GBP|KRW|đ|₫|%)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyTailRegex();

    [GeneratedRegex(@"(?<![\p{L}\d])(\d{1,3}(?:[., \u00a0]\d{3})+(?:[.,]\d{1,2})?|\d+(?:[.,]\d{1,2})?)\s*(VND|VNĐ|USD|EUR|CHF|AUD|CAD|JPY|GBP|KRW|đ|₫)(?![\p{L}\d])|(?<![\p{L}\d])(USD|EUR|CHF|AUD|CAD|JPY|GBP|KRW|\$|€|£|¥|₩)\s*(\d{1,3}(?:[., \u00a0]\d{3})+(?:[.,]\d{1,2})?|\d+(?:[.,]\d{1,2})?)(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyAmountRegex();

    [GeneratedRegex(@"(?<![\p{L}\d])(\d{1,3}(?:[., \u00a0]\d{3})+(?:[.,]\d{1,2})?|\d+(?:[.,]\d{1,2})?)(?!\d)\s*(?:\||</td>\s*<td[^>]*>)\s*(VND|VNĐ|USD|EUR|CHF|AUD|CAD|JPY|GBP|KRW|đ|₫)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SplitTableCurrencyRegex();

    [GeneratedRegex(@"(?<![\d.,])(\d{1,3}(?:[.,]\d{1,2})?)\s*%", RegexOptions.CultureInvariant)]
    private static partial Regex PercentageRegex();

    [GeneratedRegex(@"(?<![\p{L}\d])(?:\d{1,3}(?:[.,]\d{3})+(?:[.,]\d{1,4})?|\d+(?:[.,]\d{1,4})?)(?![\p{L}\d])", RegexOptions.CultureInvariant)]
    private static partial Regex BareNumberRegex();
}
