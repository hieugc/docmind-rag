namespace DocMind.Domain.Entities;

public enum AccountRole
{
    Recruiter = 0,
    Admin = 1
}

public sealed class ProvisionedAccount
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Label { get; set; }
    public string? Email { get; set; }
    public string? PasswordHash { get; set; }
    public AccountRole Role { get; init; } = AccountRole.Recruiter;
    public Guid TenantId { get; init; } = Guid.NewGuid();
    public required string InviteTokenHash { get; set; }
    public DateTimeOffset? InviteRedeemedAtUtc { get; set; }
    public int MaxNotebooks { get; set; } = 3;
    public int MaxDocuments { get; set; } = 10;
    public long MaxFileSizeBytes { get; set; } = 10 * 1024 * 1024;
    public int MaxRequestsPerDay { get; set; } = 50;
    public int? MaxOcrPagesPerFile { get; set; }
    public int? MaxOcrPagesPerDay { get; set; }
    public int? MaxTotalOcrPages { get; set; }
    public int TotalOcrPagesUsed { get; set; }
    public int RequestsUsedToday { get; set; }
    public DateTimeOffset QuotaResetAtUtc { get; set; } = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
    public DateTimeOffset ExpiresAtUtc { get; set; } = DateTimeOffset.UtcNow.AddHours(72);
    public bool IsRevoked { get; set; }
    public DateTimeOffset? TokensNotBeforeUtc { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
