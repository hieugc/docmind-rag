namespace DocMind.Infrastructure.Options;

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
    public int MaxJobAttempts { get; set; } = 5;
    public int WorkerConcurrency { get; set; } = 2;
    public double ScanCoverageThreshold { get; set; } = 0.85;
    public int MinCleanNativeCharsPerPage { get; set; } = 40;
    public double MaxNativeTextNoiseRatio { get; set; } = 0.18;
    public int OcrCacheTtlDays { get; set; } = 30;
    public bool ExternalSyncWorkerEnabled { get; set; } = true;
    public int ExternalSyncPollIntervalMinutes { get; set; } = 15;
    /// <summary>
    /// Production PDF ingestion pipeline mode: "layout_v1" (default per BUSINESS-SPEC v3.1) or "fullpage_v2" (uncropped full-page OCR).
    /// </summary>
    public string OcrPipelineMode { get; set; } = "layout_v1";

    internal bool IsFullPageMode => string.Equals(OcrPipelineMode?.Trim(), "fullpage_v2", StringComparison.OrdinalIgnoreCase);

    internal int OcrParallelism => Math.Clamp(MaxOcrParallelism, 1, 4);
}
