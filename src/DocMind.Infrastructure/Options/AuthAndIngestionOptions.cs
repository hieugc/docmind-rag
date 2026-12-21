namespace DocMind.Infrastructure.Options;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>
    /// "DemoBypass" (default for zero-config local/CI) or "Enforced" (Admin + Recruiter invite tokens).
    /// </summary>
    public string Mode { get; set; } = "DemoBypass";
    public string SigningKey { get; set; } = "docmind-dev-signing-key-change-in-production-32bytes!";
    public string AdminApiKey { get; set; } = "docmind-admin-dev-key";
    public Guid DemoTenantId { get; set; } = Guid.Parse("11111111-1111-1111-1111-111111111111");
}

public sealed class IngestionOptions
{
    public const string SectionName = "Ingestion";

    public string StagingPath { get; set; } = Path.Combine(Path.GetTempPath(), "docmind-staging");
    public int ChannelCapacity { get; set; } = 100;
    public long MaxFileSizeBytes { get; set; } = 25 * 1024 * 1024;
}
