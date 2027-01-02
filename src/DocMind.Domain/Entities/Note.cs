namespace DocMind.Domain.Entities;

public sealed class Note
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; init; }
    public string OwnerUserId { get; set; } = AccessOwnership.SystemOwner;
    public DocumentVisibility Visibility { get; set; } = DocumentVisibility.PrivateOwnerOnly;
    public required string Title { get; set; }
    public required string Content { get; set; }
    public bool IsPinnedAsSource { get; set; }
    public Guid? SourceDocumentId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
