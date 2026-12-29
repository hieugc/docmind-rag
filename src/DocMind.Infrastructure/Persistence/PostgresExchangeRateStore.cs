using System.Data;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocMind.Infrastructure.Persistence;

public sealed class PostgresExchangeRateStore(DocMindDbContext db) : IExchangeRateStore
{
    public Task<ExchangeRate?> FindDirectAsync(string from, string to, DateOnly asOf, CancellationToken ct = default)
        => db.ExchangeRates.AsNoTracking()
            .Where(rate => rate.IsActive && rate.BaseCurrency == from && rate.QuoteCurrency == to && rate.EffectiveDate <= asOf)
            .OrderByDescending(rate => rate.EffectiveDate)
            .FirstOrDefaultAsync(ct);

    public async Task<ExchangeRate?> PublishGlobalAsync(ExchangeRate rate, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var active = await db.ExchangeRates.SingleOrDefaultAsync(x => x.IsActive
                && x.BaseCurrency == rate.BaseCurrency && x.QuoteCurrency == rate.QuoteCurrency
                && x.EffectiveDate == rate.EffectiveDate, ct);
            if (active is not null && active.Rate == rate.Rate && active.Source == rate.Source)
            {
                await tx.CommitAsync(ct);
                return active;
            }

            if (active is not null)
            {
                active.IsActive = false;
                await db.SaveChangesAsync(ct);
            }
            db.ExchangeRates.Add(rate);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return rate;
        }
        catch (Exception exception) when (IsWriteConflict(exception))
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return null;
        }
    }

    private static bool IsWriteConflict(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation
                or PostgresErrorCodes.SerializationFailure }) return true;
        }
        return false;
    }
}
