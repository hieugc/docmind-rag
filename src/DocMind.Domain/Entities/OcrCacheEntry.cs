namespace DocMind.Domain.Entities;

/// <summary>
/// Cached Vision OCR output keyed by image SHA-256 hash, AI provider, and model name.
/// </summary>
public sealed class OcrCacheEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string CacheOwnerKey { get; set; } = AccessOwnership.SystemOwner;
    public string? ContentHash { get; set; }
    public int? PageNumber { get; set; }
    public required string ImageHash { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public required string MarkdownText { get; set; }
    public double Confidence { get; set; }
    public string? Warning { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
