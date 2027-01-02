namespace DocMind.Domain.Entities;

public sealed class OcrCorrection
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; init; }
    public required string OwnerUserId { get; init; }
    public Guid DocumentId { get; init; }
    public Guid ChunkId { get; init; }
    public int? PageNumber { get; init; }
    /// <summary>
    /// Nullable so account/tenant PII erasure can null raw customer text while retaining anonymized defect counts.
    /// </summary>
    public string? OriginalText { get; set; }
    public string? CorrectedText { get; set; }
    public required string ErrorCategory { get; init; }
    public string? OcrProvider { get; init; }
    public string? OcrModel { get; init; }
    public string? PromptHash { get; init; }
    public Guid? ActorAccountId { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
