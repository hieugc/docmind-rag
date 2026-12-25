namespace DocMind.Application.Abstractions;

public sealed record EffectiveOcrSettings(
    int RenderScalePx,
    int PopplerTimeoutSeconds,
    double LayoutConfidenceThreshold,
    int RegionCropPaddingPx,
    int MaxRegionsPerBatch,
    int MaxRegionsPerPage,
    double NeedsReviewThreshold,
    int VisionOcrTimeoutSeconds,
    int MaxOcrParallelism,
    int MaxOcrPagesPerFile,
    int MaxOcrPagesPerDay,
    int InspectorListLimit,
    long MaxDiagnosticsBytes,
    int DefaultMaxDocumentsPerAccount = 10)
{
    public int OcrParallelism => Math.Clamp(MaxOcrParallelism, 1, 4);
}

public sealed record SystemSettingsOverrides(
    int? RenderScalePx = null,
    int? PopplerTimeoutSeconds = null,
    double? LayoutConfidenceThreshold = null,
    int? RegionCropPaddingPx = null,
    int? MaxRegionsPerBatch = null,
    int? MaxRegionsPerPage = null,
    double? NeedsReviewThreshold = null,
    int? VisionOcrTimeoutSeconds = null,
    int? MaxOcrParallelism = null,
    int? MaxOcrPagesPerFile = null,
    int? MaxOcrPagesPerDay = null,
    int? InspectorListLimit = null,
    long? MaxDiagnosticsBytes = null,
    int? DefaultMaxDocumentsPerAccount = null);

public sealed record SystemSettingsBaseline(
    string AiProvider,
    string ChatModel,
    string EmbeddingProvider,
    string EmbeddingModel,
    int EmbeddingDimensions,
    bool ContextualPrefix,
    int ChunkMaxChars,
    int ChunkOverlapChars,
    int FullContextMaxTokens,
    string LayoutModelPath,
    string AuthMode,
    long MaxUploadBytes,
    int PopplerConcurrency);

public sealed record SystemSettingsSnapshot(
    EffectiveOcrSettings Settings,
    EffectiveOcrSettings Defaults,
    SystemSettingsOverrides Overrides,
    SystemSettingsBaseline Baseline,
    DateTimeOffset? UpdatedAtUtc);

public readonly record struct OptionalPatch<T>(bool IsSet, T? Value)
{
    public static OptionalPatch<T> Set(T? value) => new(true, value);
}

public sealed record SystemSettingsPatch(
    OptionalPatch<int?> RenderScalePx = default,
    OptionalPatch<int?> PopplerTimeoutSeconds = default,
    OptionalPatch<double?> LayoutConfidenceThreshold = default,
    OptionalPatch<int?> RegionCropPaddingPx = default,
    OptionalPatch<int?> MaxRegionsPerBatch = default,
    OptionalPatch<int?> MaxRegionsPerPage = default,
    OptionalPatch<double?> NeedsReviewThreshold = default,
    OptionalPatch<int?> VisionOcrTimeoutSeconds = default,
    OptionalPatch<int?> MaxOcrParallelism = default,
    OptionalPatch<int?> MaxOcrPagesPerFile = default,
    OptionalPatch<int?> MaxOcrPagesPerDay = default,
    OptionalPatch<int?> InspectorListLimit = default,
    OptionalPatch<long?> MaxDiagnosticsBytes = default,
    OptionalPatch<int?> DefaultMaxDocumentsPerAccount = default);

public interface ISystemSettingsProvider
{
    ValueTask<EffectiveOcrSettings> GetCurrentAsync(CancellationToken ct = default);
    Task<SystemSettingsSnapshot> GetSnapshotAsync(CancellationToken ct = default);
    Task<SystemSettingsSnapshot> UpdateAsync(SystemSettingsPatch patch, CancellationToken ct = default);
    Task<SystemSettingsSnapshot> ResetToDefaultsAsync(CancellationToken ct = default);
    void Invalidate();
}
