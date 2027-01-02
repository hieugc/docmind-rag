namespace DocMind.Domain.Entities;

public enum DocumentVisibility
{
    PrivateOwnerOnly = 0,
    TenantShared = 1
}

public enum LowOcrQualityAction
{
    ServeWithWarning = 0,
    HoldForAdminReview = 1,
    RejectRequestReupload = 2
}

public enum OcrQualityStatus
{
    NotApplicable = 0,
    Verified = 1,
    NeedsReview = 2,
    Rejected = 3
}

public static class AccessOwnership
{
    public const string SystemOwner = "system";
    public const string SharedCacheOwnerKey = "__shared__";

    public static string NormalizeOwner(string? ownerUserId)
        => string.IsNullOrWhiteSpace(ownerUserId) ? SystemOwner : ownerUserId.Trim();

    public static string ComputeCacheOwnerKey(string? ownerUserId, DocumentVisibility visibility)
        => visibility == DocumentVisibility.TenantShared
            ? SharedCacheOwnerKey
            : NormalizeOwner(ownerUserId);

    public static string ComputeWireLifecycleStatus(
        DocumentStatus status,
        IngestionJobStatus? jobStatus,
        OcrQualityStatus ocrQualityStatus,
        LowOcrQualityAction lowQualityAction = LowOcrQualityAction.ServeWithWarning)
    {
        if (ocrQualityStatus == OcrQualityStatus.Rejected)
            return "rejected";
        if (status == DocumentStatus.Failed || jobStatus == IngestionJobStatus.Failed)
            return "failed";
        if (status == DocumentStatus.Processing)
            return jobStatus switch
            {
                IngestionJobStatus.Uploading or IngestionJobStatus.Queued => "uploaded",
                IngestionJobStatus.Processing => "extracting",
                _ => "extracting"
            };
        if (ocrQualityStatus == OcrQualityStatus.NeedsReview)
            return lowQualityAction == LowOcrQualityAction.HoldForAdminReview
                ? "needs_review"
                : "ready_with_warnings";
        return "ready";
    }
}

public sealed class Tenant
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; set; }
    public string? DefaultAgentPrompt { get; set; }
    public LowOcrQualityAction LowOcrQualityAction { get; set; } = LowOcrQualityAction.ServeWithWarning;
    public bool RequireExplicitDocuments { get; set; }
    public decimal? MaxDailySpendUsd { get; set; }
    public int? MaxOcrCallsPerDay { get; set; }
    public string? SigningKeyRef { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
