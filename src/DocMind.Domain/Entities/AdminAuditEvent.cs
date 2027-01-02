namespace DocMind.Domain.Entities;

public sealed class AdminAuditEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? ActorAccountId { get; init; }
    public required string ActorLabel { get; init; }
    public Guid TargetTenantId { get; init; }
    public required string TargetOwnerUserId { get; init; }
    public Guid? DocumentId { get; init; }
    public required string Action { get; init; }
    public string? BeforeHash { get; init; }
    public string? AfterHash { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
