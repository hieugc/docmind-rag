using System.Text.Json.Serialization;

namespace DocMind.Domain.Entities;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DocumentEntityType
{
    Sku = 0,
    Vendor = 1,
    Contract = 2
}

public sealed class DocumentEntityLink
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid NotebookId { get; set; }
    public Guid DocumentId { get; set; }
    public int DocumentVersion { get; set; } = 1;
    public Guid ChunkId { get; set; }
    public Guid? NodeId { get; set; }
    public DocumentEntityType EntityType { get; set; }
    public required string NormalizedKey { get; set; }
    public required string DisplayValue { get; set; }
    public string? VendorHint { get; set; }
    public int? PageNumber { get; set; }
    public string? SectionPath { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
