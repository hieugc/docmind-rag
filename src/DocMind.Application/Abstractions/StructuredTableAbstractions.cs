using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Abstractions;

public sealed record ParsedTableRow(int RowNumber, IReadOnlyList<string> Cells);
public sealed record ParsedSheet(
    string Name,
    IReadOnlyList<ParsedTableRow> Rows,
    decimal? UnitScale = null,
    string? Currency = null);
public sealed record ParsedSpreadsheet(IReadOnlyList<ParsedSegment> Segments, IReadOnlyList<ParsedSheet> Sheets);

public interface ISpreadsheetParser : IDocumentParser
{
    Task<ParsedSpreadsheet> ParseSpreadsheetAsync(Stream content, string fileName, CancellationToken ct = default);
}

public enum SpreadsheetValueType { Empty, Number, Boolean, Text, Mixed }
public sealed record SpreadsheetColumn(string Id, string Name, SpreadsheetValueType Type);
public sealed record SpreadsheetCell(string? Text, decimal? Number, bool? Boolean);

public sealed record TableSheetEvidence(
    SpreadsheetSheet Profile, string FileName, IReadOnlyList<SpreadsheetRow> Rows, IReadOnlyList<RetrievalResult> Evidence);

public sealed record TableSelection(bool HasSpreadsheets, bool ExceedsBudget, IReadOnlyList<TableSheetEvidence> Sheets);

public sealed record SheetPreview(string Sheet, int HeaderRow, IReadOnlyList<string> Columns,
    IReadOnlyList<ParsedTableRow> Rows, bool HasMoreRows, bool HasMoreColumns)
{
    public static SheetPreview Create(SpreadsheetSheet profile, IReadOnlyList<SpreadsheetRow> rows, int rowLimit)
    {
        var columns = DocMind.Application.Services.SpreadsheetProfiles.ReadColumns(profile);
        const int columnLimit = 120;
        return new SheetPreview(profile.Name, profile.HeaderRow,
            columns.Take(columnLimit).Select(column => column.Name).ToArray(),
            rows.Take(rowLimit).Select(row => new ParsedTableRow(row.RowNumber,
                DocMind.Application.Services.SpreadsheetProfiles.ReadCells(row).Take(columnLimit)
                    .Select(cell => cell.Text is { Length: > 512 } text ? text[..512] + "…" : cell.Text ?? "").ToArray())).ToArray(),
            rows.Count > rowLimit, columns.Length > columnLimit);
    }
}

public interface IStructuredTableStore
{
    Task<SheetPreview?> ReadSheetPreviewAsync(Guid documentId, string? sheet, int firstRow, int rowLimit,
        CancellationToken ct = default);

    Task<TableSelection> ReadTablesAsync(RetrievalScope scope, int rowBudget, CancellationToken ct = default);
}

public sealed record TableFilterPlan(string Column, string Operator, string Value);

public sealed record TableQueryPlan(
    string Operation,
    string Column,
    string? Sheet = null,
    string? GroupBy = null,
    IReadOnlyList<TableFilterPlan>? Filters = null,
    string? TargetCurrency = null,
    string? AsOfDate = null);

public enum TableTranslationStatus
{
    NotTableQuery = 0,
    Planned = 1,
    Failed = 2,
    TimedOut = 3
}

public sealed record TableTranslationOutcome(
    TableTranslationStatus Status,
    TableQueryPlan? Plan = null,
    string? Reason = null);

public interface ITableQueryTranslator
{
    Task<TableQueryPlan?> TranslateAsync(
        string query,
        IReadOnlyList<TableSheetEvidence> sheets,
        CancellationToken ct = default);

    async Task<TableTranslationOutcome> TranslateDetailedAsync(
        string query,
        IReadOnlyList<TableSheetEvidence> sheets,
        CancellationToken ct = default)
    {
        var plan = await TranslateAsync(query, sheets, ct);
        return plan is null
            ? new TableTranslationOutcome(TableTranslationStatus.NotTableQuery)
            : new TableTranslationOutcome(TableTranslationStatus.Planned, plan);
    }
}

public sealed record StructuredTableAnswer(string Text, IReadOnlyList<RetrievalResult> Evidence);
public interface IStructuredTableQueryService
{
    Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default);
}
