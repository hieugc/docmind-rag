namespace DocMind.Domain.Entities;

/// <summary>
/// Tenant-scoped text-level embedding vector cache keyed by content hash and embedding configuration.
/// </summary>
public sealed class EmbeddingCacheEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public required string TextHash { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public int Dimensions { get; init; }
    public required float[] Embedding { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastAccessedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
