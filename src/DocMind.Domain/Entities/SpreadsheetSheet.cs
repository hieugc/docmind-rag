namespace DocMind.Domain.Entities;

public sealed class SpreadsheetSheet
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; init; }
    public Guid NotebookId { get; init; }
    public Guid DocumentId { get; init; }
    public required string Name { get; init; }
    public int HeaderRow { get; init; }
    public required string ColumnsJson { get; init; }
    public decimal? UnitScale { get; set; }
    public string? Currency { get; set; }
    public List<SpreadsheetRow> Rows { get; init; } = [];
}

public sealed class SpreadsheetRow
{
    public Guid TenantId { get; set; }
    public Guid SheetId { get; init; }
    public int RowNumber { get; init; }
    public Guid NodeId { get; init; }
    public required string CellsJson { get; init; }
}
