using System.Globalization;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;

namespace DocMind.Application.Services;

public sealed partial class QuoteCurrencyConversion(IExchangeRateStore store, TimeProvider clock)
{
    private static readonly Lazy<TimeZoneInfo> BusinessZone = new(FindBusinessZone);
    private static readonly HashSet<string> SupportedCurrencies = new(StringComparer.Ordinal)
    {
        "USD", "VND", "EUR", "JPY", "KRW", "CAD", "GBP", "AUD", "CHF", "CNY", "SGD"
    };

    private static TimeZoneInfo FindBusinessZone()
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById("Asia/Ho_Chi_Minh", out var zone)
            || TimeZoneInfo.TryFindSystemTimeZoneById("SE Asia Standard Time", out zone))
            return zone;

        throw new TimeZoneNotFoundException(
            "Quote FX could not find the business time zone. Install time zone data for 'Asia/Ho_Chi_Minh' or 'SE Asia Standard Time', or provide an explicit as-of date.");
    }

    public static string? NormalizeCurrency(string? code)
    {
        var currency = code?.Trim().ToUpperInvariant() switch
        {
            "VNĐ" or "₫" or "Đ" or "ĐỒNG" or "DONG" => "VND",
            "₩" or "WON" => "KRW",
            "US$" => "USD",
            "S$" => "SGD",
            "CA$" => "CAD",
            "A$" => "AUD",
            var standard => standard
        };
        return currency is not null && SupportedCurrencies.Contains(currency) ? currency : null;
    }

    internal sealed record Instruction(string Query, string Currency, DateOnly? AsOf, string? Error);
    internal sealed record Resolved(ExchangeRate? Entry, string? Error);

    internal static Instruction? ParseInstruction(string text)
    {
        var candidates = TargetCandidate().Matches(text).Cast<Match>()
            .Where(match => NormalizeCurrency(match.Groups["code"].Value) is not null).ToArray();
        if (candidates.Length == 0) return null;
        var first = candidates[0];
        var query = text[..first.Index].TrimEnd();
        if (!StructuredTableQueryService.HasFxTableIntent(query)) return null;
        var currency = NormalizeCurrency(first.Groups["code"].Value)!;
        var match = ExplicitTarget().Match(text);
        if (candidates.Length != 1 || !match.Success || match.Index != first.Index)
            return new(query, currency, null, "invalid_fx_syntax: put the FX target last, e.g. SUM(Price) in VND as of 2026-12-29.");
        var date = match.Groups["date"];
        var valid = DateOnly.TryParseExact(date.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed);
        return new(query, currency, valid ? parsed : null, date.Success && !valid ? "invalid_fx_date: use YYYY-MM-DD." : null);
    }

    internal async Task<Resolved> ResolveAsync(string from, Instruction target, CancellationToken ct)
    {
        var asOf = target.AsOf ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), BusinessZone.Value).DateTime);
        var rate = await store.FindDirectAsync(from, target.Currency, asOf, ct);
        if (rate is null || rate.Rate <= 0 || rate.EffectiveDate > asOf) return new(null, "missing_rate");
        if (asOf.DayNumber - rate.EffectiveDate.DayNumber > 7) return new(rate, "stale_rate");
        return new(rate, null);
    }

    [GeneratedRegex(@"\s+(?:(?:quy\s+đổi|quy\s+doi|đổi|doi|chuyển|chuyen|convert(?:ed)?)\s+)?(?:in|into|to|sang|theo|tính\s+bằng|tinh\s+bang|bằng|bang)\s+(?<code>[A-Z]{3}|VNĐ|₫|₩)(?:\s+(?:as\s+of|on|(?:theo\s+(?:tỷ|ty)\s+(?:giá|gia)\s+)?(?:ngày|ngay))\s+(?<date>\S+?))?[?.!]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ExplicitTarget();

    [GeneratedRegex(@"\s+(?:(?:quy\s+đổi|quy\s+doi|đổi|doi|chuyển|chuyen|convert(?:ed)?)\s+)?(?:in|into|to|sang|theo|tính\s+bằng|tinh\s+bang|bằng|bang)\s+(?<code>[A-Z]{3}\b|VNĐ\b|₫|₩)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex TargetCandidate();
}
