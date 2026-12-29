using DocMind.Domain.Entities;

namespace DocMind.Application.Abstractions;

public interface IExchangeRateStore
{
    Task<ExchangeRate?> FindDirectAsync(string from, string to, DateOnly asOf, CancellationToken ct = default);
    Task<ExchangeRate?> PublishGlobalAsync(ExchangeRate rate, CancellationToken ct = default);
}
