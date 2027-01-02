namespace DocMind.Domain.Entities;

public sealed class Notebook
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string OwnerUserId { get; set; } = AccessOwnership.SystemOwner;
    public DocumentVisibility Visibility { get; set; } = DocumentVisibility.PrivateOwnerOnly;
    public required string Title { get; set; }
    public string? Description { get; set; }
    public string? AgentPrompt { get; set; }
    public string? AgentPromptHash { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
