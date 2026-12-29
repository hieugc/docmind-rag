namespace DocMind.Domain.Entities;

public sealed class ExchangeRate
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string BaseCurrency { get; init; }
    public required string QuoteCurrency { get; init; }
    public required decimal Rate { get; init; }
    public required DateOnly EffectiveDate { get; init; }
    public required string Source { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public bool IsActive { get; set; } = true;
}
