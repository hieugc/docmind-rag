namespace DocMind.Domain.Entities;

public sealed class StoredChatMessage
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid SessionId { get; init; }
    public Guid? InReplyToId { get; init; }
    public required string Role { get; init; }
    public required string Content { get; init; }
    public string? CitationsJson { get; set; }
    public string? MetricsJson { get; set; }
    public int TokenEstimate { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
