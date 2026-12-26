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

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var hashes = deduped.Select(e => e.TextHash).Distinct(StringComparer.Ordinal).ToArray();
            var existing = await db.EmbeddingCacheEntries
                .IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId && hashes.Contains(x.TextHash))
                .ToListAsync(ct);

            var map = existing.ToDictionary(x => (x.TextHash, x.Provider, x.Model, x.Dimensions));
            foreach (var entry in deduped)
            {
                entry.TenantId = tenantId;
                var key = (entry.TextHash, entry.Provider, entry.Model, entry.Dimensions);
                if (map.TryGetValue(key, out var current))
                {
                    current.Embedding = entry.Embedding;
                    current.LastAccessedAtUtc = entry.LastAccessedAtUtc;
                }
                else
                {
                    db.EmbeddingCacheEntries.Add(entry);
                }
            }

            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateException ex) when (attempt == 0 && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                foreach (var tracked in db.ChangeTracker.Entries<EmbeddingCacheEntry>().ToArray())
                    tracked.State = EntityState.Detached;
            }
        }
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
