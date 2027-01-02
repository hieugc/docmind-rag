namespace DocMind.Infrastructure.Options;

public sealed class ObjectStorageOptions
{
    public const string SectionName = "Storage";
    public string Provider { get; set; } = "Local";
    public string LocalRoot { get; set; } = Path.Combine(AppContext.BaseDirectory, "docmind-objects");
    public string? Bucket { get; set; }
    public string Region { get; set; } = "us-east-1";
    public string? ServiceUrl { get; set; }
    public bool ForcePathStyle { get; set; }
    public bool DisablePayloadSigning { get; set; }
}
