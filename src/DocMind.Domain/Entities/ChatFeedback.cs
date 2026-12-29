namespace DocMind.Domain.Entities;

public sealed class ChatFeedback
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; init; }
    public Guid MessageId { get; init; }
    public bool IsPositive { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
