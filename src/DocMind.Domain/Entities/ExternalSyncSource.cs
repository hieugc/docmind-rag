using System.Text.Json.Serialization;

namespace DocMind.Domain.Entities;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ExternalSourceKind
{
    SingleUrl = 0,
    Sitemap = 1
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ExternalSourceStatus
{
    Active = 0,
    Partial = 1,
    Removed = 2,
    AccessRevoked = 3,
    Failed = 4
}

public sealed class ExternalSyncSource
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; set; }
    public ExternalSourceKind Kind { get; set; }
    public required string RootUrl { get; set; }
    public required string AllowedHost { get; set; }
    public ExternalSourceStatus Status { get; set; } = ExternalSourceStatus.Active;
    public string? CheckpointUrl { get; set; }
    public DateTimeOffset? LastSyncedAtUtc { get; set; }
    public int SyncIntervalMinutes { get; set; } = 1440;
    public int RetentionDays { get; set; } = 30;
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public List<ExternalSyncItem> Items { get; init; } = [];
}

public sealed class ExternalSyncItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; set; }
    public Guid SourceId { get; set; }
    public required string ExternalUrl { get; set; }
    public string? ContentHash { get; set; }
    public Guid? DocumentId { get; set; }
    public int ContentVersion { get; set; }
    public ExternalSourceStatus Status { get; set; } = ExternalSourceStatus.Active;
    public DateTimeOffset? LastSyncedAtUtc { get; set; }
    public string? LastError { get; set; }
}
