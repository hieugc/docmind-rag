using System.Globalization;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public sealed partial class StructuredTableQueryService
{
    internal static bool HasFxTableIntent(string query)
    {
        if (ParenthesizedAggregate().IsMatch(query)) return true;
        if (!NaturalAggregateOperation().IsMatch(query)) return false;
        return AccentInsensitiveText.Terms(query).Any(term =>
            term is "price" or "prices" or "gia" or "tien" or "cost" or "amount" or "total" or "tong" or "chi" or "phi");
    }

    private static bool IsQuoteAmount(string column) => Key(column) is
        "price" or "priceeach" or "listprice" or "unitprice" or "invoiceprice" or "quotedprice" or "gia" or "dongia" or "giabaogia" or "giaban";

    private static bool IsGenericPriceAlias(string column) => Key(column) is "price" or "gia";

    private static int? TryResolveQuotePriceColumn(SpreadsheetColumn[] headers, string requestedColumn, bool allowAliasAndSkip)
    {
        var byId = Array.FindIndex(headers, column => column.Id.Equals(requestedColumn, StringComparison.OrdinalIgnoreCase));
        if (byId >= 0) return byId;

        var exact = Enumerable.Range(0, headers.Length).Where(i => MatchName(headers[i].Name, requestedColumn)).ToArray();
        if (exact.Length == 1) return exact[0];
        if (exact.Length > 1) return ResolveColumn(headers, requestedColumn);

        if (!allowAliasAndSkip || !IsGenericPriceAlias(requestedColumn))
            return ResolveColumn(headers, requestedColumn);

        var quoteAliases = Enumerable.Range(0, headers.Length).Where(i => IsQuoteAmount(headers[i].Name)).ToArray();
        if (quoteAliases.Length == 1) return quoteAliases[0];
        if (quoteAliases.Length == 0) return null;
        return ResolveColumn(headers, requestedColumn);
    }

    private static string Key(string? value) => string.Concat((value ?? "").Normalize(System.Text.NormalizationForm.FormD)
        .ToLowerInvariant().Replace('đ', 'd').Where(char.IsLetterOrDigit));

    internal static bool CurrencyMatchesAmount(string text, string currency)
    {
        var withoutExponent = System.Text.RegularExpressions.Regex.Replace(text, @"(?<=\d)[eE][+-]?\d+", string.Empty);
        var hint = string.Concat(withoutExponent.Where(character => char.IsLetter(character) || character is '$' or '₫' or '€' or '£' or '¥' or '%'));
        return hint switch
        {
            "" => true,
            "$" => currency is "USD" or "CAD" or "AUD" or "SGD",
            "€" => currency == "EUR",
            "£" => currency == "GBP",
            "¥" => currency is "JPY" or "CNY",
            _ => QuoteCurrencyConversion.NormalizeCurrency(hint) == currency
        };
    }

    private readonly record struct QuoteBasis(string Sku, string Spec, string Currency, string Unit, string Vat, string Group);

    private async Task<StructuredTableAnswer> ExecuteQuotedAmountsAsync(TableRequest request, IReadOnlyList<TableSheetEvidence> sheets,
        QuoteCurrencyConversion.Instruction? target, CancellationToken ct)
    {
        var totals = new Dictionary<QuoteBasis, Aggregate>();
        var rates = new Dictionary<string, QuoteCurrencyConversion.Resolved>(StringComparer.Ordinal);
        var evidence = new List<RetrievalResult>();
        var lines = new List<string>();
        var shown = 0;
        var omittedAuditRows = 0;
        var matchedQuoteSheets = 0;
        var skippedAuxiliarySheets = 0;
        var exclusions = 0;
        var comparable = 0;
        foreach (var file in sheets.GroupBy(sheet => sheet.Profile.DocumentId))
        {
            var fileLines = new List<string> { file.First().FileName };
            var groups = new Dictionary<QuoteBasis, Aggregate>();
            var start = evidence.Count;
            var fileMatchedSheets = 0;
            foreach (var sheet in file)
            {
                var headers = SpreadsheetProfiles.ReadColumns(sheet.Profile);
                if (TryResolveQuotePriceColumn(headers, request.Column, allowAliasAndSkip: request.Sheet is null) is not int price)
                {
                    skippedAuxiliarySheets++;
                    continue;
                }
                matchedQuoteSheets++;
                fileMatchedSheets++;
                var priceColumn = IsQuoteAmount(headers[price].Name);
                var groupBy = request.GroupBy is null ? (int?)null : ResolveColumn(headers, request.GroupBy);
                var filters = request.Filters.Select(filter => (Index: ResolveColumn(headers, filter.Column),
                    filter.Operator, Value: SpreadsheetProfiles.ParseCell(filter.Value))).ToArray();
                var currencyIndex = Find("currency", "currencycode", "tiente");
                var unitIndex = Find("unit", "uom", "donvi", "donvitinh");
                var vatIndex = Find("vatbasis", "taxbasis", "cosothue");
                var scaleIndex = Find("scale", "pricescale", "heso");
                var skuIndex = Find("sku", "productcode", "itemcode", "item", "partnumber", "mahang", "masanpham");
                var specIndex = Find("specification", "spec", "quycach", "size");
                var matches = new List<SpreadsheetRow>();
                foreach (var row in sheet.Rows.OrderBy(row => row.RowNumber))
                {
                    ct.ThrowIfCancellationRequested();
                    var cells = SpreadsheetProfiles.ReadCells(row);
                    if (!filters.All(filter => Compare(cells[filter.Index], filter.Operator, filter.Value))) continue;
                    shown++;
                    var emitAudit = shown <= MaxResultRows;
                    if (!emitAudit) omittedAuditRows++;
                    matches.Add(row);

                    string? Cell(int? index) => index is int column ? cells[column].Text : null;
                    var sku = Cell(skuIndex);
                    var spec = Cell(specIndex) ?? "";
                    var currency = Cell(currencyIndex)?.ToUpperInvariant();
                    var normalizedCurrency = QuoteCurrencyConversion.NormalizeCurrency(currency);
                    var unit = Key(Cell(unitIndex)) switch
                    {
                        "ea" or "each" or "piece" or "pcs" or "pc" or "item" or "unit" or "cai" or "chiec" => "item",
                        "set" or "bo" => "set",
                        "box" or "hop" or "carton" or "thung" => "box",
                        "roll" or "cuon" => "roll",
                        "m" or "meter" or "metre" or "met" => "m",
                        "kg" => "kg",
                        _ => null
                    };
                    var vat = Key(Cell(vatIndex)) switch
                    {
                        "inclusive" or "included" or "inclvat" or "baogomvat" => "inclusive",
                        "exclusive" or "excluded" or "exclvat" or "chuabaogomvat" or "chuavat" => "exclusive",
                        _ => null
                    };
                    var scaleOk = decimal.TryParse(Cell(scaleIndex), NumberStyles.None, CultureInfo.InvariantCulture, out var scale)
                        && scale is 1m or 1000m or 1000000m;
                    if (emitAudit)
                    {
                        fileLines.Add($"{sheet.Profile.Name} · row {row.RowNumber}: SKU {sku ?? "unknown"}"
                            + $"{(spec.Length == 0 ? "" : $" / {spec}")}; original {cells[price].Text ?? "missing"} {currency ?? "unknown"}"
                            + $"; unit {unit ?? "unknown"}; VAT {vat ?? "unknown"}; scale {(scaleOk ? Format(scale) : "unknown")}.");
                    }
                    if (!priceColumn || normalizedCurrency is null || unit is null || vat is null || !scaleOk || string.IsNullOrWhiteSpace(sku)
                        || (specIndex is not null && string.IsNullOrWhiteSpace(spec)) || cells[price].Number is not decimal amount
                        || cells[price].Text is not { } priceText || !CurrencyMatchesAmount(priceText, normalizedCurrency))
                    {
                        exclusions++;
                        if (emitAudit)
                            fileLines.Add("Excluded from totals: non-price column, missing amount or unconfirmed SKU, specification, currency, unit, VAT or scale.");
                        continue;
                    }

                    var normalized = amount * scale;
                    var resultCurrency = normalizedCurrency;
                    if (target is not null && normalizedCurrency != target.Currency)
                    {
                        if (!rates.TryGetValue(normalizedCurrency, out var resolved))
                            rates[normalizedCurrency] = resolved = currencyConversion is null
                                ? new(null, "missing_rate")
                                : await currencyConversion.ResolveAsync(normalizedCurrency, target, ct);
                        if (resolved.Error is not null || resolved.Entry is null)
                        {
                            exclusions++;
                            if (emitAudit)
                                fileLines.Add($"Excluded from {target.Currency} totals: {resolved.Error ?? "missing_rate"} ({normalizedCurrency}/{target.Currency}).");
                            continue;
                        }

                        var rate = resolved.Entry;
                        normalized *= rate.Rate;
                        resultCurrency = target.Currency;
                        if (emitAudit)
                        {
                            fileLines.Add($"Converted {Format(normalized)} {resultCurrency} before rounding; rate {Format(rate.Rate)}"
                                + $" ({normalizedCurrency}/{resultCurrency}), effective {rate.EffectiveDate:yyyy-MM-dd}, source {rate.Source}, revision {rate.Id}.");
                        }
                    }

                    var basis = new QuoteBasis(sku, spec, resultCurrency, unit, vat, Cell(groupBy) ?? "");
                    if (!groups.ContainsKey(basis) && groups.Count >= MaxResultRows)
                        return Unavailable("More than 100 distinct quote groups match. Narrow the selection with WHERE.");
                    if (!totals.ContainsKey(basis) && totals.Count >= MaxResultRows)
                        return Unavailable("More than 100 distinct quote groups match. Narrow the selection with WHERE.");
                    Add(groups, basis, normalized);
                    Add(totals, basis, normalized);
                    comparable++;
                }

                var ranges = BuildEvidence(sheet, matches);
                if (ranges.Count > MaxCitationRanges - evidence.Count)
                    return Unavailable("This result spans too many separate source ranges. Narrow the selection.");
                if (ranges.Sum(hit => hit.SourceMeta!.RowEnd - hit.SourceMeta.RowStart + 1) != matches.Count)
                    throw new InvalidDataException("Missing row provenance.");
                evidence.AddRange(ranges);

                int? Find(params string[] names)
                {
                    var indices = Enumerable.Range(0, headers.Length).Where(index => names.Contains(Key(headers[index].Name))).ToArray();
                    return indices.Length == 1 ? indices[0] : null;
                }
            }

            if (fileMatchedSheets == 0) continue;
            lines.AddRange(fileLines);
            WriteGroups(groups);
            if (evidence.Count > start)
                lines.Add(string.Join(' ', Enumerable.Range(start + 1, evidence.Count - start).Select(n => $"[{n}]")));
        }

        if (matchedQuoteSheets == 0)
            throw new InvalidDataException($"Column '{request.Column}' was not found on any matching quote sheet.");
        if (skippedAuxiliarySheets > 0)
            lines.Add($"Skipped {skippedAuxiliarySheets} non-price sheet(s) without a matching '{request.Column}' column.");
        if (omittedAuditRows > 0)
            lines.Add($"{omittedAuditRows} additional quote row(s) evaluated (per-row trace capped at {MaxResultRows}; narrow with WHERE to inspect individual rows).");
        if (matchedQuoteSheets > 1 && comparable > 0)
        {
            lines.Add("Combined by matching SKU/specification, currency, unit and VAT basis (not a cross-group total):");
            WriteGroups(totals);
        }
        if (exclusions > 0) lines.Add($"Incomplete coverage: {exclusions} row(s) excluded; any totals above apply only to compatible, verified rows.");
        if (shown == 0) lines.Add("No rows match the filter.");
        return new StructuredTableAnswer(string.Join("\n", lines), evidence);

        void WriteGroups(Dictionary<QuoteBasis, Aggregate> groups)
        {
            foreach (var (basis, aggregate) in groups)
            {
                var digits = target is null ? (int?)null : basis.Currency is "VND" or "JPY" ? 0 : 2;
                lines.Add($"{FormatAggregate(basis.Group, aggregate, request, request.GroupBy is not null, digits)}"
                    + $" · {basis.Sku}{(basis.Spec.Length == 0 ? "" : $" / {basis.Spec}")} · {basis.Currency}/{basis.Unit} · VAT {basis.Vat}");
                if (digits is int precision && request.Operation == Operation.Sum)
                {
                    var delta = decimal.Round(aggregate.Sum, precision, MidpointRounding.AwayFromZero) - aggregate.SumRoundedQuoteLines;
                    if (delta != 0) lines.Add($"Rounding difference versus sum of rounded lines: {Format(delta)} {basis.Currency}.");
                }
            }
        }

        static void Add(Dictionary<QuoteBasis, Aggregate> groups, QuoteBasis basis, decimal amount)
        {
            if (!groups.TryGetValue(basis, out var aggregate)) groups[basis] = aggregate = new Aggregate();
            aggregate.Count++;
            aggregate.Sum += amount;
            aggregate.SumRoundedQuoteLines += decimal.Round(amount, basis.Currency is "VND" or "JPY" ? 0 : 2,
                MidpointRounding.AwayFromZero);
            aggregate.Minimum = aggregate.Minimum is decimal min ? Math.Min(amount, min) : amount;
            aggregate.Maximum = aggregate.Maximum is decimal max ? Math.Max(amount, max) : amount;
        }
    }
}
