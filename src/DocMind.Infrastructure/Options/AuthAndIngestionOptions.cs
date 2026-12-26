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
    public bool PdfLayoutRegions { get; set; }
    public Uri? PdfLayoutSidecarUrl { get; set; }
    public long MaxDecompressedBytes { get; set; } = 100L * 1024 * 1024;
    public int MaxArchiveEntries { get; set; } = 2000;
    public double MaxArchiveCompressionRatio { get; set; } = 200;
    public int MaxOcrPagesPerFile { get; set; } = 30;
    public int MaxOcrPagesPerDay { get; set; } = 100;
    public int MaxOcrCallsPerDay { get; set; } = 300;
    public int DefaultMaxTotalOcrPagesPerAccount { get; set; } = 100;
    public int DefaultMaxDocumentsPerAccount { get; set; } = 10;
    public int VisionOcrTimeoutSeconds { get; set; } = 45;

    public string LayoutModelPath { get; set; } = "doclayout_yolo.onnx";
    public int RegionCropPaddingPx { get; set; } = 10;
    public int MaxRegionsPerBatch { get; set; } = 6;
    public int MaxRegionsPerPage { get; set; } = 500;
    public int RenderScalePx { get; set; } = 2000;
    public int HighDpiRegionScalePx { get; set; } = 3200;
    public int PopplerTimeoutSeconds { get; set; } = 15;
    public int PopplerConcurrency { get; set; } = 2;
    public double LayoutConfidenceThreshold { get; set; } = 0.25;
    public double NeedsReviewThreshold { get; set; } = 0.75;
    public int MaxOcrEscalationsPerPage { get; set; } = 3;
    public int MaxOcrEscalationsPerDocument { get; set; } = 15;
    public int InspectorListLimit { get; set; } = 200;
    public long MaxDiagnosticsBytes { get; set; } = 4L * 1024 * 1024;
    public int ChunkMaxChars { get; set; } = 800;
    public int ChunkOverlapChars { get; set; } = 150;
    public bool AllowMockInDevelopment { get; set; }
    public int MaxOcrParallelism { get; set; } = 3;
    public double ScanCoverageThreshold { get; set; } = 0.85;
    public int MinCleanNativeCharsPerPage { get; set; } = 40;
    public double MaxNativeTextNoiseRatio { get; set; } = 0.18;

    internal int OcrParallelism => Math.Clamp(MaxOcrParallelism, 1, 4);
}

public sealed class ApiOptions
{
    public const string SectionName = "Api";

    public long MaxUploadBytes { get; set; } = 50L * 1024 * 1024;
    public int RagRateLimitPermitsPerMinute { get; set; } = 60;
    public int AuthRedeemRateLimitPermitsPerMinute { get; set; } = 10;
    public string[] TrustedProxies { get; set; } = [];
    public string[] TrustedNetworks { get; set; } = [];
    public bool TrustCloudflareHeaders { get; set; } = true;
    public int ForwardLimit { get; set; } = 1;
}
