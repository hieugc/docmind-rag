using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Abstractions;

public sealed record ParsedTableRow(int RowNumber, IReadOnlyList<string> Cells);
public sealed record ParsedSheet(string Name, IReadOnlyList<ParsedTableRow> Rows);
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

public interface IStructuredTableStore
{
    Task<TableSelection> ReadTablesAsync(RetrievalScope scope, int rowBudget, CancellationToken ct = default);
}

public sealed record StructuredTableAnswer(string Text, IReadOnlyList<RetrievalResult> Evidence);
public interface IStructuredTableQueryService
{
    Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default);
}
