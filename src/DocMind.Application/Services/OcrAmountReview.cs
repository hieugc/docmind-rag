using System.Text.RegularExpressions;

namespace DocMind.Application.Services;

/// <summary>Separates the cancellation of an amount from the reliability of its transcription.</summary>
internal static partial class OcrAmountReview
{
    internal const string Unverified = "UnverifiedSupersededAmount";

    public static bool Required(string text) => CancelledAmounts(text).Any();

    public static bool Agree(string first, string second)
    {
        // Compare digits in their original order, never elect the most confident conflicting read.
        var original = CancelledAmounts(first).Select(Digits).ToArray();
        return original.Length > 0 && original.SequenceEqual(CancelledAmounts(second).Select(Digits));
    }

    public static string Mask(string text, bool forCalculation = false)
    {
        var amounts = CancelledAmounts(text).ToArray();
        if (amounts.Length == 0) return text;
        var result = new System.Text.StringBuilder(text.Length);
        var start = 0;
        foreach (var amount in amounts)
        {
            result.Append(text, start, amount.Index - start);
            result.Append(forCalculation ? "" : "[giá đã hủy, cần xác minh chữ số]");
            start = amount.Index + amount.Length;
        }
        return result.Append(text, start, text.Length - start).ToString();
    }

    private static string Digits(Match match) => string.Concat(match.Value.Where(char.IsAsciiDigit));

    private static IEnumerable<Match> CancelledAmounts(string text)
    {
        if (!Cancellation().IsMatch(text) && !Strike().IsMatch(text)) yield break;

        var strikes = Strike().Matches(text);
        var inTable = text.Contains("<tr", StringComparison.OrdinalIgnoreCase) || text.Contains('|');
        var stamp = !inTable && Cancellation().IsMatch(text);
        var strikeIndex = 0;
        foreach (Match amount in Amount().Matches(text))
        {
            while (strikeIndex < strikes.Count && strikes[strikeIndex].Index + strikes[strikeIndex].Length <= amount.Index)
                strikeIndex++;
            if (strikeIndex < strikes.Count && strikes[strikeIndex].Index <= amount.Index)
            {
                yield return amount;
                continue;
            }

            // A stamp may be transcribed on a separate line from its price. Never carry it
            // across table rows or onto an independently labelled current amount.
            var start = Math.Max(0, amount.Index - 256);
            var end = Math.Min(text.Length, amount.Index + amount.Length + 256);
            var before = text.AsSpan(start, amount.Index - start);
            var after = text.AsSpan(amount.Index, end - amount.Index);
            var rowStart = before.LastIndexOf("<tr", StringComparison.OrdinalIgnoreCase);
            var rowEnd = after.IndexOf("</tr", StringComparison.OrdinalIgnoreCase);
            var left = rowStart >= 0 ? rowStart : before.LastIndexOf('\n') + 1;
            var right = rowEnd >= 0 ? rowEnd : after.IndexOf('\n');
            var line = text.AsSpan(start + left, before.Length - left + (right < 0 ? after.Length : right));
            // In a mixed line the last status before the digits belongs to this price.
            var label = before[left..];
            var cancelled = LastEnd(Cancellation(), label);
            var current = LastEnd(Current(), label);
            if (current > cancelled) continue;
            if (cancelled > 0 || Cancellation().IsMatch(line) || (stamp && strikes.Count == 0 && !Current().IsMatch(line)))
                yield return amount;
        }
    }

    private static int LastEnd(Regex pattern, ReadOnlySpan<char> text)
    {
        var end = 0;
        foreach (var match in pattern.EnumerateMatches(text)) end = match.Index + match.Length;
        return end;
    }

    [GeneratedRegex(@"(?<![\p{L}\d])(?:\d{1,3}(?:[., \u00a0]\d{3}){1,5}|\d{5,16}|\d{1,4}(?=\s*(?:VND|VNĐ|đ|₫|USD|EUR)\b))(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Amount();

    [GeneratedRegex(@"~~[^~\r\n]+~~|<(?:del|s|strike)\b[^>]*>[^<]+</(?:del|s|strike)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Strike();

    [GeneratedRegex(@"\b(?:superseded|struck[ -]?through|strikethrough|crossed out|đã h[ủu]y bỏ|không còn hiệu lực|gạch (?:bỏ|ngang))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Cancellation();

    [GeneratedRegex(@"\b(?:hiệu lực|hiện hành|giá mới|current|active|revised|effective)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Current();
}
