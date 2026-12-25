namespace DocMind.Domain.Entities;

public sealed class SystemSettings
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;
    public int? RenderScalePx { get; set; }
    public int? PopplerTimeoutSeconds { get; set; }
    public double? LayoutConfidenceThreshold { get; set; }
    public int? RegionCropPaddingPx { get; set; }
    public int? MaxRegionsPerBatch { get; set; }
    public int? MaxRegionsPerPage { get; set; }
    public double? NeedsReviewThreshold { get; set; }
    public int? VisionOcrTimeoutSeconds { get; set; }
    public int? MaxOcrParallelism { get; set; }
    public int? MaxOcrPagesPerFile { get; set; }
    public int? MaxOcrPagesPerDay { get; set; }
    public int? InspectorListLimit { get; set; }
    public long? MaxDiagnosticsBytes { get; set; }
    public int? DefaultMaxDocumentsPerAccount { get; set; }
    public DateTimeOffset? UpdatedAtUtc { get; set; }
}
