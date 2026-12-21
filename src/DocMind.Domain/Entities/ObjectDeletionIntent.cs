namespace DocMind.Domain.Entities;

public sealed class ObjectDeletionIntent
{
    public Guid TenantId { get; init; }
    public Guid DocumentId { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
