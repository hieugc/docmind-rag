using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore
{
    public async Task<IReadOnlyDictionary<string, float[]>> GetManyAsync(
        Guid tenantId,
        IReadOnlyCollection<string> textHashes,
        string provider,
        string model,
        int dimensions,
        DateTimeOffset minLastAccessedUtc,
        CancellationToken ct = default)
    {
        if (textHashes.Count == 0 || tenantId == Guid.Empty)
            return new Dictionary<string, float[]>();

        var distinctHashes = textHashes.Distinct(StringComparer.Ordinal).ToArray();
        var hits = await db.EmbeddingCacheEntries
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && x.Provider == provider
                && x.Model == model
                && x.Dimensions == dimensions
                && x.LastAccessedAtUtc >= minLastAccessedUtc
                && distinctHashes.Contains(x.TextHash))
            .Select(x => new { x.TextHash, x.Embedding })
            .ToListAsync(ct);

        if (hits.Count == 0)
            return new Dictionary<string, float[]>();

        var hitHashes = hits.Select(h => h.TextHash).ToArray();
        var now = DateTimeOffset.UtcNow;
        await db.EmbeddingCacheEntries
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId
                && x.Provider == provider
                && x.Model == model
                && x.Dimensions == dimensions
                && hitHashes.Contains(x.TextHash))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastAccessedAtUtc, now), ct);

        return hits.ToDictionary(h => h.TextHash, h => h.Embedding, StringComparer.Ordinal);
    }

    public async Task SetManyAsync(
        Guid tenantId,
        IReadOnlyList<EmbeddingCacheEntry> entries,
        CancellationToken ct = default)
    {
        if (entries.Count == 0 || tenantId == Guid.Empty) return;

        var deduped = entries
            .GroupBy(e => (e.TextHash, e.Provider, e.Model, e.Dimensions))
            .Select(g => g.Last())
            .ToArray();

        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        foreach (var entry in deduped)
        {
            var id = entry.Id == Guid.Empty ? Guid.NewGuid() : entry.Id;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO embedding_cache_entries ("Id", "TenantId", "TextHash", "Provider", "Model", "Dimensions", "Embedding", "CreatedAtUtc", "LastAccessedAtUtc")
                VALUES ({id}, {tenantId}, {entry.TextHash}, {entry.Provider}, {entry.Model}, {entry.Dimensions}, {entry.Embedding}, {entry.CreatedAtUtc}, {entry.LastAccessedAtUtc})
                ON CONFLICT ("TenantId", "TextHash", "Provider", "Model", "Dimensions") DO UPDATE SET
                    "Embedding" = EXCLUDED."Embedding",
                    "LastAccessedAtUtc" = EXCLUDED."LastAccessedAtUtc"
                """, ct);
        }
        if (tx is not null)
            await tx.CommitAsync(ct);
    }

    public async Task<int> PruneExpiredAsync(
        Guid tenantId,
        DateTimeOffset expiredBeforeUtc,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return 0;
        return await db.EmbeddingCacheEntries
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.LastAccessedAtUtc < expiredBeforeUtc)
            .ExecuteDeleteAsync(ct);
    }
}
