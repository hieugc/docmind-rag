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
    public int MinImageDimensionPx { get; set; } = 64;
    public int MinImageBytes { get; set; } = 2048;
    public PdfLayoutMode PdfLayoutMode { get; set; } = PdfLayoutMode.HybridPdfPig;
    public Uri? PdfLayoutSidecarUrl { get; set; }
    public long MaxDecompressedBytes { get; set; } = 100L * 1024 * 1024;
    public int MaxArchiveEntries { get; set; } = 2000;
    public double MaxArchiveCompressionRatio { get; set; } = 200;
    public int MaxOcrPagesPerFile { get; set; } = 30;
    public int MaxOcrPagesPerDay { get; set; } = 100;
    public int VisionOcrTimeoutSeconds { get; set; } = 45;
}

public enum PdfLayoutMode { HybridPdfPig, LayoutSidecar, FullPageVision }
