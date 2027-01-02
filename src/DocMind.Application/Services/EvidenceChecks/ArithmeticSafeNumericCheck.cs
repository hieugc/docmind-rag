using System.Text.RegularExpressions;
using DocMind.Domain.Models;

namespace DocMind.Application.Services.EvidenceChecks;

/// <summary>
/// Post-generation atomic numeric sanity check evaluating claim figures against full retrieved
/// <see cref="RetrievalResult.Content"/> (never truncated snippets when hits are provided) and
/// exempting only verified <c>&lt;table_calculation&gt;</c> outputs or algebraically verified derivations.
/// </summary>
public static partial class ArithmeticSafeNumericCheck
{
    public static bool HasDirectNumericContradiction(
        string claim,
        IReadOnlyList<string> citedContents,
        string? tableCalculation = null)
    {
        if (citedContents.Count == 0) return false;
        var combinedSource = string.Join('\n', citedContents);
        var tableText = tableCalculation ?? string.Empty;

        // 1) Percentage contradiction check.
        var claimPercents = EvidenceCheckSyntax.ExtractPercentages(claim);
        var sourcePercents = EvidenceCheckSyntax.ExtractPercentages(combinedSource);
        if (claimPercents.Count > 0 && sourcePercents.Count > 0)
        {
            var tablePercents = string.IsNullOrEmpty(tableText) ? [] : EvidenceCheckSyntax.ExtractPercentages(tableText);
            if (claimPercents.Any(p => !sourcePercents.Contains(p) && !tablePercents.Contains(p)))
                return true;
        }

        // 2) Same-currency amount check (exempt only verified <table_calculation> values or verified algebra).
        var claimAmounts = EvidenceCheckSyntax.ExtractCurrencyValues(claim);
        if (claimAmounts.Count == 0) return false;

        var sourceAmounts = EvidenceCheckSyntax.ExtractCurrencyValues(combinedSource);
        var tableAmounts = string.IsNullOrEmpty(tableText) ? [] : EvidenceCheckSyntax.ExtractCurrencyValues(tableText);
        var tableNumbers = string.IsNullOrEmpty(tableText) ? [] : EvidenceCheckSyntax.ExtractBareNumbers(tableText);

        foreach (var (currency, value) in claimAmounts)
        {
            var sameCurrencySource = sourceAmounts
                .Where(s => string.Equals(s.Currency, currency, StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Value)
                .Distinct()
                .ToArray();
            if (sameCurrencySource.Length == 0) continue;

            if (sameCurrencySource.Any(s => NearlyEqual(s, value)))
                continue;

            if (tableAmounts.Any(t => string.Equals(t.Currency, currency, StringComparison.OrdinalIgnoreCase) && NearlyEqual(t.Value, value))
                || tableNumbers.Any(n => NearlyEqual(n, value)))
                continue;

            if (IsAlgebraicallyDerivedFromSources(claim, value, sameCurrencySource, sourcePercents))
                continue;

            return true;
        }

        return false;
    }

    private static bool IsAlgebraicallyDerivedFromSources(
        string claim,
        decimal claimedValue,
        decimal[] sameCurrencySource,
        HashSet<decimal> sourcePercents)
    {
        foreach (Match m in BinaryEquationRegex().Matches(claim))
        {
            if (!EvidenceCheckSyntax.TryParseNormalizedAmount(m.Groups[1].Value, out var left)
                || !EvidenceCheckSyntax.TryParseNormalizedAmount(m.Groups[3].Value, out var right))
                continue;

            var op = m.Groups[2].Value;
            var leftIsSource = sameCurrencySource.Any(s => NearlyEqual(s, left));
            var rightIsSource = sameCurrencySource.Any(s => NearlyEqual(s, right));
            var rightIsFactor = IsValidMultiplier(right, sourcePercents);
            var leftIsFactor = IsValidMultiplier(left, sourcePercents);

            decimal? computed = op switch
            {
                "+" when leftIsSource && rightIsSource => left + right,
                "-" when leftIsSource && rightIsSource => Math.Abs(left - right),
                "*" or "×" or "x" or "X" when (leftIsSource && (rightIsSource || rightIsFactor))
                    || (rightIsSource && leftIsFactor) => left * right,
                "/" or "÷" when leftIsSource && right > 0m && (rightIsSource || rightIsFactor) => left / right,
                _ => null
            };
            if (computed is decimal result && NearlyEqual(result, claimedValue))
                return true;
        }

        foreach (var src in sameCurrencySource)
        {
            foreach (var pct in sourcePercents)
            {
                var rate = pct / 100m;
                if (NearlyEqual(src * (1m + rate), claimedValue)
                    || NearlyEqual(src * (1m - rate), claimedValue)
                    || NearlyEqual(src * rate, claimedValue))
                    return true;
            }
        }

        if (sameCurrencySource.Length >= 2)
        {
            var total = 0m;
            foreach (var s in sameCurrencySource) total += s;
            if (NearlyEqual(total, claimedValue)) return true;

            for (var i = 0; i < sameCurrencySource.Length; i++)
            {
                for (var j = i + 1; j < sameCurrencySource.Length; j++)
                {
                    if (NearlyEqual(sameCurrencySource[i] + sameCurrencySource[j], claimedValue)
                        || NearlyEqual(Math.Abs(sameCurrencySource[i] - sameCurrencySource[j]), claimedValue))
                        return true;
                }
            }
        }

        return false;
    }

    private static bool IsValidMultiplier(decimal candidate, HashSet<decimal> sourcePercents)
    {
        if (candidate <= 0m) return false;
        if (candidate >= 1m && candidate <= 10_000m && decimal.Truncate(candidate) == candidate)
            return true;
        foreach (var pct in sourcePercents)
        {
            var rate = pct / 100m;
            if (Math.Abs(candidate - (1m + rate)) <= 0.0001m
                || Math.Abs(candidate - (1m - rate)) <= 0.0001m
                || Math.Abs(candidate - rate) <= 0.0001m)
                return true;
        }
        return false;
    }

    private static bool NearlyEqual(decimal a, decimal b)
    {
        var diff = Math.Abs(a - b);
        if (diff <= 0.02m) return true;
        var scale = Math.Max(Math.Abs(a), Math.Abs(b));
        return scale > 0m && diff <= scale * 0.001m;
    }

    [GeneratedRegex(@"(\d+(?:[.,]\d+)*)\s*([+\-*×xX/÷])\s*(\d+(?:[.,]\d+)*)", RegexOptions.CultureInvariant)]
    private static partial Regex BinaryEquationRegex();
}
