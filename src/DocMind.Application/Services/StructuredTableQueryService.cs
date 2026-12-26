using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;

namespace DocMind.Application.Services;

public sealed partial class StructuredTableQueryService(IStructuredTableStore tables) : IStructuredTableQueryService
{
    private const int RowBudget = 100_000;
    private const int MaxResultRows = 100;
    private const int MaxCitationRanges = 120;

    public async Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default)
    {
        if (query.Length > 4000 || (!AnalyticalIntent().IsMatch(query) && !RowFilterIntent().IsMatch(query))) return null;
        var hasExplicitSyntax = HasExplicitTableSyntax(query);
        var selection = await tables.ReadTablesAsync(scope, RowBudget, ct);
        if (!selection.HasSpreadsheets) return null;
        if (!hasExplicitSyntax && (selection.ExceedsBudget || selection.Sheets.Count == 0)) return null;
        if (selection.ExceedsBudget) return Unavailable("The selection exceeds the exact calculation limit. Select a sheet or row batch.");
        if (selection.Sheets.Count == 0) return Unavailable("Rebuild or re-upload the spreadsheet to enable exact calculations.");

        try
        {
            var request = Parse(query);
            var sheets = selection.Sheets.Where(sheet => request.Sheet is null
                || MatchName(request.Sheet, sheet.Profile.Name) || MatchName(request.Sheet, sheet.FileName)).ToArray();
            if (!hasExplicitSyntax && request.Sheet is not null && sheets.Length == 0) return null;
            if (request.Sheet is null && sheets.Length > 1)
            {
                var named = sheets.Where(sheet => query.Contains(sheet.Profile.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (named.Length != 0) sheets = named;
            }

            if (sheets.Length != 1)
                return hasExplicitSyntax ? Unavailable("Specify one selected sheet using FROM and its sheet name.") : null;
            return Execute(request, sheets[0], ct);
        }
        catch (InvalidDataException ex)
        {
            // Natural language questions containing words like "maximum" or "total" should fall through
            // to semantic/hybrid RAG instead of failing on unmatched spreadsheet columns.
            return hasExplicitSyntax ? Unavailable(ex.Message) : null;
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

    private static StructuredTableAnswer Execute(TableRequest request, TableSheetEvidence sheet, CancellationToken ct)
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

        var groups = new Dictionary<string, Aggregate>(StringComparer.Ordinal);
        if (groupColumn is null) groups.Add("", new Aggregate());
        var displayed = new List<string>();
        var matches = new List<SpreadsheetRow>();
        foreach (var row in sheet.Rows.OrderBy(row => row.RowNumber))
        {
            ct.ThrowIfCancellationRequested();
            var cells = SpreadsheetProfiles.ReadCells(row);
            if (!predicates.All(filter => Compare(cells[filter.Index], filter.Operator, filter.Value))) continue;
            if (request.Operation == Operation.Rows)
            {
                displayed.Add($"Row {row.RowNumber}: {string.Join(" | ", cells.Select(cell => cell.Text ?? "—"))}");
                if (displayed.Count > MaxResultRows) return Unavailable("More than 100 rows match. Narrow the filter to display results.");
                matches.Add(row);
                continue;
            }

            var group = groupColumn is int groupIndex ? cells[groupIndex].Text ?? "(blank)" : "";
            if (!groups.TryGetValue(group, out var aggregate))
            {
                if (groups.Count >= MaxResultRows) return Unavailable("More than 100 groups match. Narrow the selection.");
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

        var phrases = request.Operation == Operation.Rows
            ? displayed
            : groups.Select(group => FormatAggregate(group.Key, group.Value, request, groupColumn.HasValue)).ToList();
        if (phrases.Count == 0) phrases.Add("No rows match the filter.");
        var evidence = BuildEvidence(sheet, matches);
        if (evidence.Count > MaxCitationRanges) return Unavailable("This result spans too many separate source ranges. Narrow the selection.");
        var references = string.Join(' ', Enumerable.Range(1, evidence.Count).Select(number => $"[{number}]"));
        return new StructuredTableAnswer(
            $"Sheet: {sheet.Profile.Name}\n\n{string.Join("\n", phrases)}{(references.Length == 0 ? "" : $"\n\n{references}")}", evidence);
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

    private static string FormatAggregate(string group, Aggregate value, TableRequest request, bool grouped)
    {
        var number = request.Operation switch
        {
            Operation.Count => value.Count.ToString(CultureInfo.InvariantCulture),
            _ when value.Count == 0 => "No numeric values",
            Operation.Sum => Format(value.Sum),
            Operation.Average => $"{Format(value.Sum / value.Count)} (sum {Format(value.Sum)} ÷ {value.Count})",
            Operation.Minimum => Format(value.Minimum!.Value),
            Operation.Maximum => Format(value.Maximum!.Value),
            _ => throw new InvalidOperationException("Unsupported aggregate.")
        };
        var label = request.Operation switch
        {
            Operation.Average => "AVG",
            Operation.Minimum => "MIN",
            Operation.Maximum => "MAX",
            _ => request.Operation.ToString().ToUpperInvariant()
        };
        return $"{(grouped ? group + ": " : "")}{label}({request.Column}) = {number}";
    }

    private static string Format(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);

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

    private static TableRequest Parse(string query)
    {
        var (expression, fields) = SplitClauses(query.Trim().TrimEnd('?', ';'));

        var match = AggregateExpression().Match(expression);
        var term = match.Success ? match.Groups["operation"].Value.ToLowerInvariant() : "";
        var operation = term switch
        {
            "sum" or "total" or "tổng" => Operation.Sum,
            "count" or "how many" or "đếm" => Operation.Count,
            "avg" or "average" or "trung bình" => Operation.Average,
            "min" or "minimum" or "nhỏ nhất" => Operation.Minimum,
            "max" or "maximum" or "lớn nhất" => Operation.Maximum,
            _ => Operation.Rows
        };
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

    [GeneratedRegex(@"\b(sum|total|count|how many|avg|average|min|minimum|max|maximum|group by|tổng|đếm|trung bình|nhỏ nhất|lớn nhất)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnalyticalIntent();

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
        public decimal? Minimum { get; set; }
        public decimal? Maximum { get; set; }
    }
}
