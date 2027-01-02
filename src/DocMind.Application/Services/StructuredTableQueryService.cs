using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;

namespace DocMind.Application.Services;

public sealed partial class StructuredTableQueryService(
    IStructuredTableStore tables,
    ITableQueryTranslator? translator = null,
    QuoteCurrencyConversion? currencyConversion = null) : IStructuredTableQueryService
{
    private const int RowBudget = 100_000;
    private const int MaxResultRows = 100;
    private const int MaxCitationRanges = 120;
    private const int MaxTranslatedFilters = 10;

    private static readonly HashSet<string> AllowedOperators = new(StringComparer.Ordinal)
    {
        "=", "!=", "<>", ">", ">=", "<", "<="
    };

    private static readonly HashSet<string> GroupPrepositions = new(StringComparer.OrdinalIgnoreCase)
    {
        "by", "per", "each", "theo", "tung"
    };

    private static readonly HashSet<string> FilterPrepositions = new(StringComparer.OrdinalIgnoreCase)
    {
        "in", "for", "from", "of", "tai", "o", "cua"
    };

    private static readonly HashSet<string> IgnoredFilterTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "this", "that", "all", "each", "every", "sheet", "table", "file",
        "spreadsheet", "workbook", "excel", "csv", "dataset", "bang", "file", "tep"
    };

    public async Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default)
    {
        if (query.Length > 4000 || (translator is null && !AnalyticalIntent().IsMatch(query) && !RowFilterIntent().IsMatch(query))) return null;
        var targetCurrency = QuoteCurrencyConversion.ParseInstruction(query);
        if (targetCurrency?.Error is { } fxError) return Unavailable(fxError);
        if (targetCurrency is not null) query = targetCurrency.Query;
        var hasExplicitSyntax = HasExplicitTableSyntax(query);
        var selection = await tables.ReadTablesAsync(scope, RowBudget, ct);
        if (!selection.HasSpreadsheets) return null;
        if (!hasExplicitSyntax && (selection.ExceedsBudget || selection.Sheets.Count == 0)) return null;
        if (selection.ExceedsBudget) return Unavailable("The selection exceeds the exact calculation limit. Select a sheet or row batch.");
        if (selection.Sheets.Count == 0) return Unavailable("Rebuild or re-upload the spreadsheet to enable exact calculations.");

        try
        {
            var sheets = selection.Sheets;
            if (hasExplicitSyntax)
            {
                var request = Parse(query);
                var candidates = SelectSheets(sheets, request.Sheet);
                if (candidates.Count == 0)
                    return targetCurrency is not null
                        ? Unavailable($"No spreadsheet or table matches '{request.Sheet}'.")
                        : null;
                return await ExecuteAsync(request, candidates, targetCurrency, ct);
            }

            // Skip regex natural-language matching when the query asks for currency conversion that
            // QuoteCurrencyConversion could not parse; otherwise it would return an unconverted total before table.plan runs.
            var hasFxCue = targetCurrency is null && HasCurrencyConversionCue(query);
            if (!hasFxCue && TryMatchNaturalLanguage(query, sheets, out var matched, out var natural))
                return await ExecuteAsync(natural, matched, targetCurrency, ct);

            if (translator is null) return null;
            var translated = await translator.TranslateDetailedAsync(query, sheets, ct);
            if (translated.Status == TableTranslationStatus.NotTableQuery)
                return null;
            if (translated.Status == TableTranslationStatus.TimedOut)
            {
                return AnalyticalIntent().IsMatch(query) || RowFilterIntent().IsMatch(query) || hasFxCue
                    ? Unavailable("Exact table calculation could not complete in time. Please specify the exact sheet or column name.")
                    : null;
            }
            if (translated.Status == TableTranslationStatus.Failed || translated.Plan is null)
            {
                return Unavailable("Exact table calculation could not identify the requested column or operation. Please specify the exact sheet or column name.");
            }
            var plan = translated.Plan;
            if (targetCurrency is null && !string.IsNullOrWhiteSpace(plan.TargetCurrency))
            {
                var normalizedCurrency = QuoteCurrencyConversion.NormalizeCurrency(plan.TargetCurrency);
                if (normalizedCurrency is not null)
                {
                    DateOnly? parsedDate = null;
                    if (!string.IsNullOrWhiteSpace(plan.AsOfDate))
                    {
                        if (!DateOnly.TryParseExact(plan.AsOfDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                            return Unavailable("invalid_fx_date: use YYYY-MM-DD.");
                        parsedDate = d;
                    }
                    targetCurrency = new QuoteCurrencyConversion.Instruction(query, normalizedCurrency, parsedDate, null);
                }
            }
            var targets = SelectSheets(sheets, plan.Sheet);
            var matchedTargets = new List<TableSheetEvidence>();
            TableRequest? validated = null;
            foreach (var target in targets)
            {
                if (!TryBuildFromPlan(plan, target, out var request))
                {
                    // Preserve strict explicit-sheet rejection for standard queries, while allowing
                    // FX quote queries targeting a multi-sheet workbook to skip non-price sibling sheets.
                    if (targetCurrency is null && !string.IsNullOrWhiteSpace(plan.Sheet))
                        return null;
                    continue;
                }
                matchedTargets.Add(target);
                validated ??= request;
            }
            if (validated is null)
            {
                return targetCurrency is not null
                    ? Unavailable($"No compatible quote price column '{plan.Column}' found for currency conversion.")
                    : null;
            }
            return await ExecuteAsync(validated, matchedTargets, targetCurrency, ct);
        }
        catch (InvalidDataException ex)
        {
            return (ParenthesizedAggregate().IsMatch(query) && selection.Sheets.Count == 1) || targetCurrency is not null
                ? Unavailable(ex.Message)
                : null;
        }
        catch (OverflowException)
        {
            return Unavailable("This calculation exceeds the supported decimal range.");
        }
    }

    private static bool HasExplicitTableSyntax(string query)
        => ParenthesizedAggregate().IsMatch(query)
            || RowFilterIntent().IsMatch(query)
            || GroupByIntent().IsMatch(query);

    internal static bool HasCurrencyConversionCue(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        var norm = string.Join(' ', AccentInsensitiveText.Terms(query));
        if (norm.Length == 0) return false;
        return norm.Contains("quy doi", StringComparison.Ordinal)
            || norm.Contains("doi sang", StringComparison.Ordinal)
            || norm.Contains("ty gia", StringComparison.Ordinal)
            || norm.Contains("tien viet", StringComparison.Ordinal)
            || norm.Contains("viet nam dong", StringComparison.Ordinal)
            || norm.Contains("exchange rate", StringComparison.Ordinal)
            || norm.Contains("convert", StringComparison.Ordinal)
            || norm.Contains("chuyen sang", StringComparison.Ordinal);
    }

    private static IReadOnlyList<TableSheetEvidence> SelectSheets(IReadOnlyList<TableSheetEvidence> sheets, string? name)
        => string.IsNullOrWhiteSpace(name) ? sheets : sheets.Where(sheet =>
            MatchName(name, sheet.Profile.Name) || MatchName(name, sheet.FileName)).ToArray();

    private async Task<StructuredTableAnswer> ExecuteAsync(TableRequest request, IReadOnlyList<TableSheetEvidence> sheets,
        QuoteCurrencyConversion.Instruction? target, CancellationToken ct)
    {
        var anyQuoteAmount = IsQuoteAmount(request.Column) || sheets.Any(sheet =>
        {
            var columns = SpreadsheetProfiles.ReadColumns(sheet.Profile);
            return columns.Any(column => (MatchName(column.Name, request.Column)
                || column.Id.Equals(request.Column, StringComparison.OrdinalIgnoreCase)) && IsQuoteAmount(column.Name));
        });
        var hasQuoteContext = target is not null
            || sheets.Count > 1
            || sheets.Any(sheet =>
            {
                var cols = SpreadsheetProfiles.ReadColumns(sheet.Profile);
                return cols.Any(c => Key(c.Name) is "currency" or "ccy" or "tiente" or "loaitien"
                    or "unit" or "uom" or "donvi" or "vat" or "vatbasis" or "taxbasis" or "scale");
            });
        if (anyQuoteAmount && hasQuoteContext && request.Operation is not (Operation.Count or Operation.Rows))
            return await ExecuteQuotedAmountsAsync(request, sheets, target, ct);
        if (target is not null && request.Operation is not (Operation.Count or Operation.Rows))
            return Unavailable("FX applies only to identified price columns.");
        return Execute(request, sheets, ct);
    }

    private static StructuredTableAnswer Execute(TableRequest request, IReadOnlyList<TableSheetEvidence> sheets, CancellationToken ct)
    {

        var totals = new Dictionary<string, Aggregate>(StringComparer.Ordinal);
        var evidence = new List<Domain.Models.RetrievalResult>();
        var lines = new List<string>();
        var rowCount = 0;
        foreach (var file in sheets.GroupBy(s => s.Profile.DocumentId))
        {
            var first = file.First();
            var groups = new Dictionary<string, Aggregate>(StringComparer.Ordinal);
            var displayed = new List<string>();
            var start = evidence.Count;
            foreach (var sheet in file)
            {
                var matches = Accumulate(request, sheet, groups, displayed, ct);
                if (request.Operation == Operation.Rows && (rowCount += matches.Count) > MaxResultRows)
                    return Unavailable("More than 100 rows match. Narrow the filter to display results.");
                var ranges = BuildEvidence(sheet, matches);
                if (ranges.Count > MaxCitationRanges - evidence.Count)
                    return Unavailable("This result spans too many separate source ranges. Narrow the selection.");
                if (ranges.Sum(h => h.SourceMeta!.RowEnd - h.SourceMeta.RowStart + 1) != matches.Count)
                    throw new InvalidDataException("Missing row provenance.");
                evidence.AddRange(ranges);
            }

            var fileScale = ResolveUniformUnitMetadata(file);
            lines.Add(sheets.Count == 1 ? $"Sheet: {first.Profile.Name}" : $"{first.FileName} · {string.Join(", ", file.Select(s => s.Profile.Name))}");
            foreach (var (key, value) in groups)
            {
                displayed.Add(FormatAggregate(key, value, request, request.GroupBy is not null, includeCellCount: true,
                    unitScale: fileScale.UnitScale, currency: fileScale.Currency));
                if (sheets.Count == 1) continue;
                if (!totals.TryGetValue(key, out var total)) totals[key] = total = new Aggregate();
                if (totals.Count > MaxResultRows) return Unavailable("More than 100 groups match. Narrow the selection.");
                total.Count += value.Count;
                total.Sum += value.Sum;
                if (value.Minimum is decimal min) total.Minimum = Math.Min(min, total.Minimum ?? min);
                if (value.Maximum is decimal max) total.Maximum = Math.Max(max, total.Maximum ?? max);
            }
            if (displayed.Count == 0) displayed.Add("No rows match the filter.");
            lines.AddRange(displayed);
            if (evidence.Count > start)
                lines.Add(string.Join(' ', Enumerable.Range(start + 1, evidence.Count - start).Select(n => $"[{n}]")));
            if (lines.Count > MaxResultRows + MaxCitationRanges * 2)
                return Unavailable("Too many result groups. Narrow the selection.");
        }
        if (totals.Count > 0)
        {
            var combinedScale = ResolveUniformUnitMetadata(sheets);
            lines.Add("Combined:");
            lines.AddRange(totals.Select(g => FormatAggregate(g.Key, g.Value, request, request.GroupBy is not null,
                includeCellCount: true, unitScale: combinedScale.UnitScale, currency: combinedScale.Currency)));
        }
        return new StructuredTableAnswer(string.Join("\n", lines), evidence);
    }

    private static List<SpreadsheetRow> Accumulate(TableRequest request, TableSheetEvidence sheet,
        Dictionary<string, Aggregate> groups, List<string> displayed, CancellationToken ct)
    {
        var headers = SpreadsheetProfiles.ReadColumns(sheet.Profile);
        var valueColumn = request.Column == "*" ? (int?)null : ResolveColumn(headers, request.Column);
        var groupColumn = request.GroupBy is null ? (int?)null : ResolveColumn(headers, request.GroupBy);
        var predicates = request.Filters.Select(filter => (Index: ResolveColumn(headers, filter.Column),
            filter.Operator, Value: SpreadsheetProfiles.ParseCell(filter.Value))).ToArray();
        if (request.Operation is not (Operation.Count or Operation.Rows) && valueColumn is null)
            throw new InvalidDataException("Name the numeric column to aggregate.");
        if (request.Operation == Operation.Rows && groupColumn.HasValue)
            throw new InvalidDataException("Use an aggregate with GROUP BY.");

        if (groupColumn is null && request.Operation != Operation.Rows) groups.TryAdd("", new Aggregate());
        var matches = new List<SpreadsheetRow>();
        foreach (var row in sheet.Rows.OrderBy(row => row.RowNumber))
        {
            ct.ThrowIfCancellationRequested();
            var cells = SpreadsheetProfiles.ReadCells(row);
            if (!predicates.All(filter => Compare(cells[filter.Index], filter.Operator, filter.Value))) continue;
            if (request.Operation == Operation.Rows)
            {
                displayed.Add($"{sheet.Profile.Name} · Row {row.RowNumber}: {string.Join(" | ", cells.Select(cell => cell.Text ?? "—"))}");
                if (displayed.Count > MaxResultRows) throw new InvalidDataException("More than 100 rows match. Narrow the filter to display results.");
                matches.Add(row);
                continue;
            }

            var group = groupColumn is int groupIndex ? cells[groupIndex].Text ?? "(blank)" : "";
            if (!groups.TryGetValue(group, out var aggregate))
            {
                if (groups.Count >= MaxResultRows) throw new InvalidDataException("More than 100 groups match. Narrow the selection.");
                aggregate = new Aggregate();
                groups.Add(group, aggregate);
            }

            var cell = valueColumn is int index ? cells[index] : null;
            if (request.Operation == Operation.Count)
            {
                if (valueColumn is not null && cell?.Text is null) continue;
                aggregate.Count++;
            }
            else if (cell?.Number is decimal number)
            {
                aggregate.Count++;
                if (request.Operation is Operation.Sum or Operation.Average) aggregate.Sum += number;
                aggregate.Minimum = aggregate.Minimum is decimal min ? Math.Min(number, min) : number;
                aggregate.Maximum = aggregate.Maximum is decimal max ? Math.Max(number, max) : number;
            }
            else
            {
                continue;
            }
            matches.Add(row);
        }

        return matches;
    }

    private static List<Domain.Models.RetrievalResult> BuildEvidence(TableSheetEvidence sheet, IReadOnlyList<SpreadsheetRow> rows)
    {
        var byNode = sheet.Evidence.Where(hit => hit.NodeId.HasValue && hit.SourceMeta is not null)
            .DistinctBy(hit => hit.NodeId).ToDictionary(hit => hit.NodeId!.Value);
        var evidence = new List<Domain.Models.RetrievalResult>();
        foreach (var group in rows.GroupBy(row => row.NodeId))
        {
            if (!byNode.TryGetValue(group.Key, out var hit)) continue;
            var indices = group.Select(row => row.RowNumber).ToArray();
            var start = indices[0];
            var end = start;
            foreach (var index in indices.Skip(1))
            {
                if (index != end + 1)
                {
                    AddRange(start, end);
                    start = index;
                }
                end = index;
            }
            AddRange(start, end);
            if (evidence.Count > MaxCitationRanges) break;

            void AddRange(int first, int last)
            {
                evidence.Add(hit with
                {
                    SourceMeta = hit.SourceMeta! with { RowStart = first, RowEnd = last },
                    Content = $"{sheet.Profile.Name} · rows {first}–{last}"
                });
            }
        }
        return evidence;
    }

    private static (decimal? UnitScale, string? Currency) ResolveUniformUnitMetadata(IEnumerable<TableSheetEvidence> sheets)
    {
        var arr = sheets.ToArray();
        if (arr.Length == 0) return (null, null);
        var scales = arr.Select(s => s.Profile.UnitScale).Distinct().ToArray();
        var currencies = arr.Select(s => s.Profile.Currency).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return (scales.Length == 1 ? scales[0] : null, currencies.Length == 1 ? currencies[0] : null);
    }

    private static string FormatAggregate(string group, Aggregate value, TableRequest request, bool grouped,
        int? digits = null, bool includeCellCount = false, decimal? unitScale = null, string? currency = null)
    {
        var number = request.Operation switch
        {
            Operation.Count => value.Count.ToString(CultureInfo.InvariantCulture),
            _ when value.Count == 0 => "No numeric values",
            Operation.Sum => Display(value.Sum),
            Operation.Average => $"{Display(value.Sum / value.Count)} (sum {Format(value.Sum)} ÷ {value.Count})",
            Operation.Minimum => Display(value.Minimum!.Value),
            Operation.Maximum => Display(value.Maximum!.Value),
            _ => throw new InvalidOperationException("Unsupported aggregate.")
        };
        var label = request.Operation switch
        {
            Operation.Average => "AVG",
            Operation.Minimum => "MIN",
            Operation.Maximum => "MAX",
            _ => request.Operation.ToString().ToUpperInvariant()
        };
        var primary = $"{(grouped ? group + ": " : "")}{label}({request.Column}) = {number}";
        if (includeCellCount && request.Operation is Operation.Sum or Operation.Average && value.Count > 0)
        {
            // Never infer Vietnamese "tỷ" or any currency solely from raw magnitude; emit persisted
            // table-scoped UnitScale / Currency metadata when present, or omit gracefully for legacy null sheets.
            var unitHint = string.Empty;
            if (unitScale is decimal scale && scale > 0m)
            {
                var scaleStr = scale.ToString("N0", CultureInfo.InvariantCulture);
                var ccySuffix = string.IsNullOrWhiteSpace(currency) ? string.Empty : $" {currency}";
                unitHint = $" [unit scale: ×{scaleStr}{ccySuffix}]";
            }
            else if (!string.IsNullOrWhiteSpace(currency))
            {
                unitHint = $" [currency: {currency}]";
            }
            return $"{primary}\n  (non-empty numeric cells: {value.Count}){unitHint}";
        }
        return primary;

        string Display(decimal amount) => Format(digits is int precision
            ? decimal.Round(amount, precision, MidpointRounding.AwayFromZero) : amount);
    }

    private static string Format(decimal value)
    {
        // Strip IEEE-754 double serialization noise from Excel cells (e.g., 11388173.16999999996603 -> 11388173.17)
        // while preserving exact small decimals like FX rates (e.g., 0.00003937) and clean fractions (-614545.625).
        var rounded = decimal.Round(value, 6, MidpointRounding.AwayFromZero);
        if (value != 0m && Math.Abs(value - rounded) <= Math.Abs(value) * 0.000000001m)
            value = rounded;
        return (value / 1.0000000000000000000000000000m).ToString("G29", CultureInfo.InvariantCulture);
    }

    private static bool Compare(SpreadsheetCell cell, string operation, SpreadsheetCell expected)
    {
        if (cell.Text is null || expected.Text is null) return false;
        var comparison = expected.Number is decimal right
            ? cell.Number is decimal left ? left.CompareTo(right) : (int?)null
            : string.Compare(cell.Text, expected.Text, StringComparison.OrdinalIgnoreCase);

        return comparison.HasValue && operation switch
        {
            "=" => comparison == 0,
            "!=" or "<>" => comparison != 0,
            ">" => comparison > 0,
            ">=" => comparison >= 0,
            "<" => comparison < 0,
            "<=" => comparison <= 0,
            _ => false
        };
    }

    private static int ResolveColumn(SpreadsheetColumn[] columns, string name)
    {
        var byId = Array.FindIndex(columns, column => column.Id.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (byId >= 0) return byId;
        var named = Enumerable.Range(0, columns.Length).Where(i => MatchName(columns[i].Name, name)).ToArray();
        if (named.Length == 1) return named[0];
        var available = string.Join(", ", columns.Take(20).Select(column => $"{column.Id} ({column.Name})"));
        throw new InvalidDataException($"Column '{name}' is missing or ambiguous. Use a column ID: {available}.");
    }

    private static bool MatchName(string left, string right)
        => AccentInsensitiveText.Terms(left).SequenceEqual(AccentInsensitiveText.Terms(right))
            && (!string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right));

    private static bool TryMatchNaturalLanguage(
        string query,
        IReadOnlyList<TableSheetEvidence> allSheets,
        out IReadOnlyList<TableSheetEvidence> matchedSheet,
        out TableRequest request)
    {
        matchedSheet = default!;
        request = default!;

        if (FilterClauseHint().IsMatch(query) || query.IndexOfAny(['=', '<', '>']) >= 0)
            return false;

        var opMatch = NaturalAggregateOperation().Match(query);
        if (!opMatch.Success)
            return false;

        var operation = ParseOperation(opMatch.Groups["op"].Value);
        if (operation == Operation.Rows)
            return false;

        var queryTerms = AccentInsensitiveText.Terms(query).ToArray();
        if (queryTerms.Length == 0)
            return false;

        var namedSheets = allSheets
            .Where(s => SheetMatchesQueryTerms(s, queryTerms))
            .ToArray();
        var candidates = namedSheets.Length > 0 ? namedSheets : allSheets;

        var resolved = new List<(TableSheetEvidence Sheet, TableRequest Request)>();
        foreach (var sheet in candidates)
        {
            var columns = SpreadsheetProfiles.ReadColumns(sheet.Profile);
            var matches = FindColumnMatches(queryTerms, columns);
            if (HasUnmatchedFilterPreposition(queryTerms, matches, sheet))
                continue;

            if (!TryBuildNaturalRequest(operation, sheet, queryTerms, matches, out var built))
                continue;

            resolved.Add((sheet, built));
        }

        if (resolved.Count == 0) return false;

        if (resolved.Any(item => !MatchName(item.Request.Column, resolved[0].Request.Column)
            || item.Request.GroupBy != resolved[0].Request.GroupBy)) return false;
        matchedSheet = resolved.Select(item => item.Sheet).ToArray();
        request = resolved[0].Request;
        return true;
    }

    private static bool TryBuildNaturalRequest(
        Operation operation,
        TableSheetEvidence sheet,
        IReadOnlyList<string> queryTerms,
        IReadOnlyList<(SpreadsheetColumn Column, int Start, int Length)> matches,
        out TableRequest request)
    {
        request = default!;

        var groupMatches = matches
            .Where(m => m.Start > 0 && GroupPrepositions.Contains(queryTerms[m.Start - 1]))
            .ToArray();
        if (groupMatches.Length > 1)
            return false;

        var groupCol = groupMatches.Length == 1 ? groupMatches[0] : default;
        var valueMatches = matches
            .Where(m => groupMatches.Length == 0 || m.Start != groupCol.Start)
            .ToArray();

        if (operation == Operation.Count)
        {
            if (valueMatches.Length > 1) return false;
            var countCol = valueMatches.Length == 1 ? valueMatches[0].Column.Name : "*";
            if (countCol == "*" && !CountRowHint().IsMatch(string.Join(' ', queryTerms)))
                return false;

            request = new TableRequest(operation, countCol, sheet.Profile.Name,
                groupMatches.Length == 1 ? groupCol.Column.Name : null, []);
            return true;
        }

        var numericValues = valueMatches
            .Where(m => m.Column.Type is SpreadsheetValueType.Number or SpreadsheetValueType.Mixed)
            .ToArray();
        if (numericValues.Length != 1 || valueMatches.Length != 1)
            return false;

        request = new TableRequest(operation, numericValues[0].Column.Name, sheet.Profile.Name,
            groupMatches.Length == 1 ? groupCol.Column.Name : null, []);
        return true;
    }

    private static bool HasUnmatchedFilterPreposition(
        IReadOnlyList<string> queryTerms,
        IReadOnlyList<(SpreadsheetColumn Column, int Start, int Length)> matches,
        TableSheetEvidence sheet)
    {
        var sheetTerms = AccentInsensitiveText.Terms(sheet.Profile.Name).ToArray();
        var fileTerms = AccentInsensitiveText.Terms(Path.GetFileNameWithoutExtension(sheet.FileName)).ToArray();
        for (var i = 0; i < queryTerms.Count - 1; i++)
        {
            if (!FilterPrepositions.Contains(queryTerms[i])) continue;
            var next = queryTerms[i + 1];
            if (IgnoredFilterTargets.Contains(next) || GroupPrepositions.Contains(next)) continue;
            if (matches.Any(m => m.Start == i + 1)) continue;
            if (ContainsSequenceAt(queryTerms, i + 1, sheetTerms) || ContainsSequenceAt(queryTerms, i + 1, fileTerms)) continue;
            return true;
        }
        return false;
    }

    private static List<(SpreadsheetColumn Column, int Start, int Length)> FindColumnMatches(
        IReadOnlyList<string> queryTerms,
        SpreadsheetColumn[] columns)
    {
        var candidates = new List<(SpreadsheetColumn Column, string[] Terms)>();
        foreach (var col in columns)
        {
            var terms = AccentInsensitiveText.Terms(col.Name).ToArray();
            if (terms.Length > 0) candidates.Add((col, terms));
        }

        // Longest column names win so multi-word columns take precedence over single-word overlaps.
        var used = new bool[queryTerms.Count];
        var found = new List<(SpreadsheetColumn Column, int Start, int Length)>();
        foreach (var (col, terms) in candidates.OrderByDescending(c => c.Terms.Length))
        {
            for (var start = 0; start <= queryTerms.Count - terms.Length; start++)
            {
                if (!ContainsSequenceAt(queryTerms, start, terms)) continue;
                var overlaps = false;
                for (var k = start; k < start + terms.Length; k++)
                {
                    if (used[k]) { overlaps = true; break; }
                }
                if (overlaps) continue;
                for (var k = start; k < start + terms.Length; k++) used[k] = true;
                found.Add((col, start, terms.Length));
            }
        }
        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        return found;
    }

    private static bool SheetMatchesQueryTerms(TableSheetEvidence sheet, IReadOnlyList<string> queryTerms)
    {
        var sheetTerms = AccentInsensitiveText.Terms(sheet.Profile.Name).ToArray();
        var fileTerms = AccentInsensitiveText.Terms(Path.GetFileNameWithoutExtension(sheet.FileName)).ToArray();
        for (var i = 0; i < queryTerms.Count; i++)
        {
            if (ContainsSequenceAt(queryTerms, i, sheetTerms) || ContainsSequenceAt(queryTerms, i, fileTerms))
                return true;
        }
        return false;
    }

    private static bool ContainsSequenceAt(IReadOnlyList<string> haystack, int offset, IReadOnlyList<string> needle)
    {
        if (needle.Count == 0 || offset + needle.Count > haystack.Count) return false;
        for (var i = 0; i < needle.Count; i++)
        {
            if (!string.Equals(haystack[offset + i], needle[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static bool TryBuildFromPlan(
        TableQueryPlan plan,
        TableSheetEvidence sheet,
        out TableRequest request)
    {
        request = default!;

        if (string.IsNullOrWhiteSpace(plan.Operation) || string.IsNullOrWhiteSpace(plan.Column))
            return false;

        if (!TryParseOperation(plan.Operation.Trim(), out var op))
            return false;
        if (op == Operation.Rows && !plan.Column.Trim().Equals("*", StringComparison.Ordinal))
            return false;

        var columns = SpreadsheetProfiles.ReadColumns(sheet.Profile);

        var colName = plan.Column.Trim();
        if (colName == "*")
        {
            if (op is not (Operation.Count or Operation.Rows)) return false;
        }
        else if (!TryResolveColumnName(columns, colName, out colName))
        {
            return false;
        }

        string? groupBy = null;
        if (!string.IsNullOrWhiteSpace(plan.GroupBy))
        {
            if (op == Operation.Rows || !TryResolveColumnName(columns, plan.GroupBy.Trim(), out groupBy))
                return false;
        }

        var filters = new List<Filter>();
        if (plan.Filters is { Count: > 0 })
        {
            if (plan.Filters.Count > MaxTranslatedFilters) return false;
            foreach (var f in plan.Filters)
            {
                if (string.IsNullOrWhiteSpace(f.Column) || string.IsNullOrWhiteSpace(f.Operator) || f.Value is null)
                    return false;
                var opToken = f.Operator.Trim();
                if (!AllowedOperators.Contains(opToken) || !TryResolveColumnName(columns, f.Column.Trim(), out var filterCol))
                    return false;
                filters.Add(new Filter(filterCol, opToken, f.Value.Trim()));
            }
        }

        request = new TableRequest(op, colName, sheet.Profile.Name, groupBy, filters);
        return true;
    }

    private static bool TryResolveColumnName(SpreadsheetColumn[] columns, string name, out string canonicalName)
    {
        canonicalName = name;
        try
        {
            var index = ResolveColumn(columns, name);
            canonicalName = columns[index].Name;
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool TryParseOperation(string token, out Operation operation)
    {
        switch (token.ToLowerInvariant())
        {
            case "sum" or "total" or "tổng":
                operation = Operation.Sum;
                return true;
            case "count" or "how many" or "đếm":
                operation = Operation.Count;
                return true;
            case "avg" or "average" or "trung bình":
                operation = Operation.Average;
                return true;
            case "min" or "minimum" or "nhỏ nhất":
                operation = Operation.Minimum;
                return true;
            case "max" or "maximum" or "lớn nhất":
                operation = Operation.Maximum;
                return true;
            case "rows":
                operation = Operation.Rows;
                return true;
            default:
                operation = Operation.Rows;
                return false;
        }
    }

    private static Operation ParseOperation(string token)
        => TryParseOperation(token, out var op) ? op : Operation.Rows;

    private static TableRequest Parse(string query)
    {
        var (expression, fields) = SplitClauses(query.Trim().TrimEnd('?', ';'));

        var match = AggregateExpression().Match(expression);
        var term = match.Success ? match.Groups["operation"].Value.ToLowerInvariant() : "";
        var operation = match.Success ? ParseOperation(term) : Operation.Rows;
        var column = match.Success ? match.Groups["column"].Value : "*";
        if (string.IsNullOrWhiteSpace(column) || operation == Operation.Count && column.Trim().Equals("rows", StringComparison.OrdinalIgnoreCase))
            column = "*";
        if (!match.Success && !fields.ContainsKey("WHERE"))
            throw new InvalidDataException("Use an aggregate expression such as SUM(Amount), COUNT(*), or a WHERE filter.");

        var filters = new List<Filter>();
        if (fields.TryGetValue("WHERE", out var filterText))
        {
            var offset = 0;
            foreach (Match parsed in Predicate().Matches(filterText))
            {
                if (parsed.Index != offset) break;
                offset += parsed.Length;
                filters.Add(new Filter(Unquote(parsed.Groups["column"].Value), parsed.Groups["op"].Value,
                    Unquote(parsed.Groups["value"].Value)));
            }
            if (offset != filterText.Length)
                throw new InvalidDataException("Use filters such as WHERE Region = 'North' AND Amount >= 10.");
        }

        return new TableRequest(operation, Unquote(column), UnquoteOptional(fields.GetValueOrDefault("FROM")),
            UnquoteOptional(fields.GetValueOrDefault("GROUP BY")), filters);
    }

    private static (string Expression, Dictionary<string, string> Fields) SplitClauses(string query)
    {
        // Consume quoted values and identifiers whole so their words stay in the current field.
        var clauses = ClauseTokens().Matches(query).Where(token => token.Groups["clause"].Success).ToArray();
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var expression = clauses.Length == 0 ? query : query[..clauses[0].Index].TrimEnd();
        for (var i = 0; i < clauses.Length; i++)
        {
            var token = clauses[i];
            var clause = token.Value.ToUpperInvariant();
            var start = token.Index + token.Length;
            var end = i + 1 < clauses.Length ? clauses[i + 1].Index : query.Length;
            var value = query[start..end].Trim();
            if (!fields.TryAdd(clause, value))
                throw new InvalidDataException($"Use {clause} only once per query.");
            if (value.Length == 0)
                throw new InvalidDataException($"The {clause} clause is empty.");
        }
        return (expression, fields);
    }

    private static string? UnquoteOptional(string? value) => string.IsNullOrWhiteSpace(value) ? null : Unquote(value);

    private static string Unquote(string value) => value.Trim().Trim('"', '\'', '`', '[', ']');

    private static StructuredTableAnswer Unavailable(string message) => new(message, []);

    [GeneratedRegex(@"\b(sum|total|count|how many|avg|average|min|minimum|max|maximum|group by|break\s*down|tổng|đếm|trung bình|nhỏ nhất|lớn nhất)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnalyticalIntent();

    [GeneratedRegex(@"\b(?<op>sum|total|count|how\s+many|avg|average|min|minimum|max|maximum|tổng|đếm|trung\s+bình|nhỏ\s+nhất|lớn\s+nhất)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NaturalAggregateOperation();

    [GeneratedRegex(@"\b(where|when|only|if)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FilterClauseHint();

    [GeneratedRegex(@"\b(rows?|records?|entries|items|dong|ban ghi)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CountRowHint();

    [GeneratedRegex("""'[^']*'|"[^"]*"|`[^`]*`|\[[^\]]*\]|(?<=\s)(?<clause>GROUP BY|WHERE|FROM)(?=\s|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClauseTokens();

    [GeneratedRegex(@"\b(?<operation>sum|total|count|how many|avg|average|min|minimum|max|maximum|tổng|đếm|trung bình|nhỏ nhất|lớn nhất)\b\s*(?:\(\s*(?<column>[^)]+)\s*\)|(?:of\s+)?(?<column>.*))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AggregateExpression();

    [GeneratedRegex(@"\b(sum|total|count|how many|avg|average|min|minimum|max|maximum|tổng|đếm|trung bình|nhỏ nhất|lớn nhất)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ParenthesizedAggregate();

    [GeneratedRegex(@"\bgroup\s+by\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GroupByIntent();

    [GeneratedRegex(@"\bwhere\s+[^=<>!]+[=<>]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RowFilterIntent();

    [GeneratedRegex("""\G\s*(?<column>[^=<>!]+?)\s*(?<op>>=|<=|!=|<>|=|>|<)\s*(?<value>'[^']*'|"[^"]*"|[^'"<>!=]+?)\s*(?:\s+AND\s+|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Predicate();

    private enum Operation { Sum, Count, Average, Minimum, Maximum, Rows }
    private sealed record TableRequest(Operation Operation, string Column, string? Sheet, string? GroupBy, IReadOnlyList<Filter> Filters);
    private sealed record Filter(string Column, string Operator, string Value);

    private sealed class Aggregate
    {
        public int Count { get; set; }
        public decimal Sum { get; set; }
        public decimal SumRoundedQuoteLines { get; set; }
        public decimal? Minimum { get; set; }
        public decimal? Maximum { get; set; }
    }
}
