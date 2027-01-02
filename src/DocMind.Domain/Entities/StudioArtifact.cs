namespace DocMind.Domain.Entities;

public enum StudioArtifactType
{
    Summary = 0,
    Faq = 1,
    StudyGuide = 2,
    Mindmap = 3
}

public sealed class StudioArtifact
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; init; }
    public string OwnerUserId { get; set; } = AccessOwnership.SystemOwner;
    public DocumentVisibility Visibility { get; set; } = DocumentVisibility.PrivateOwnerOnly;
    public StudioArtifactType Type { get; init; }
    public required string Title { get; init; }
    public required string Content { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
