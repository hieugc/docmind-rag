using DocMind.Domain.Entities;

namespace DocMind.Application.Abstractions;

public interface IEmbeddingCacheStore
{
    Task<IReadOnlyDictionary<string, float[]>> GetManyAsync(
        Guid tenantId,
        IReadOnlyCollection<string> textHashes,
        string provider,
        string model,
        int dimensions,
        DateTimeOffset minLastAccessedUtc,
        CancellationToken ct = default);

    Task SetManyAsync(
        Guid tenantId,
        IReadOnlyList<EmbeddingCacheEntry> entries,
        CancellationToken ct = default);

    Task<int> PruneExpiredAsync(
        Guid tenantId,
        DateTimeOffset expiredBeforeUtc,
        CancellationToken ct = default);

    Task<int> PruneExpiredBatchAsync(
        DateTimeOffset expiredBeforeUtc,
        int batchSize,
        CancellationToken ct = default) => Task.FromResult(0);
}
