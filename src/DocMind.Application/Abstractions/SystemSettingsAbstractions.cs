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
    int DefaultMaxDocumentsPerAccount = 10,
    string OcrProvider = "Mock",
    string OcrModel = "Mock",
    string ChatProvider = "Mock",
    string ChatModel = "Mock",
    int ChatContextWindowTokens = 0,
    int? ChatMaxOutputTokens = null,
    int FullContextMaxTokens = 40000,
    string EmbeddingProvider = "Mock",
    string EmbeddingModel = "Mock")
{
    public int OcrParallelism => Math.Clamp(MaxOcrParallelism, 1, 4);

    public int EffectiveContextWindowTokens => ChatContextWindowTokens > 0
        ? ChatContextWindowTokens
        : ChatProvider.Equals("Ollama", StringComparison.OrdinalIgnoreCase)
            ? 8192
            : ChatProvider.Equals("Mock", StringComparison.OrdinalIgnoreCase)
                ? 0
                : 128_000;

    public int EffectiveFullContextMaxTokens => EffectiveContextWindowTokens > 0
        ? Math.Min(FullContextMaxTokens, Math.Max(0, (int)(EffectiveContextWindowTokens * 0.60)))
        : FullContextMaxTokens;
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
    int? DefaultMaxDocumentsPerAccount = null,
    string? OcrProvider = null,
    string? OcrModel = null,
    string? ChatProvider = null,
    string? ChatModel = null,
    int? ChatContextWindowTokens = null,
    int? ChatMaxOutputTokens = null,
    int? FullContextMaxTokens = null,
    string? EmbeddingProvider = null,
    string? EmbeddingModel = null);

public sealed record ProviderCapabilityStatus(
    string Provider,
    bool Configured,
    bool Reachable,
    string? BaseUrlHint,
    IReadOnlyList<string> Models,
    IReadOnlyList<string>? EmbeddingModels = null,
    bool? EmbeddingConfigured = null);

public sealed record SystemSettingsCapabilities(
    IReadOnlyList<ProviderCapabilityStatus> Providers,
    int RequiredEmbeddingDimensions = 1536);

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
    int PopplerConcurrency,
    string OcrProvider = "Mock",
    string OcrModel = "Mock",
    string ChatProvider = "Mock",
    int ChatContextWindowTokens = 0,
    int? ChatMaxOutputTokens = null);

public sealed record SystemSettingsSnapshot(
    EffectiveOcrSettings Settings,
    EffectiveOcrSettings Defaults,
    SystemSettingsOverrides Overrides,
    SystemSettingsBaseline Baseline,
    DateTimeOffset? UpdatedAtUtc,
    SystemSettingsCapabilities? Capabilities = null,
    string? ActiveEmbeddingSignature = null,
    int PendingReindexCount = 0);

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
    OptionalPatch<int?> DefaultMaxDocumentsPerAccount = default,
    OptionalPatch<string?> OcrProvider = default,
    OptionalPatch<string?> OcrModel = default,
    OptionalPatch<string?> ChatProvider = default,
    OptionalPatch<string?> ChatModel = default,
    OptionalPatch<int?> ChatContextWindowTokens = default,
    OptionalPatch<int?> ChatMaxOutputTokens = default,
    OptionalPatch<int?> FullContextMaxTokens = default,
    OptionalPatch<string?> EmbeddingProvider = default,
    OptionalPatch<string?> EmbeddingModel = default,
    bool ConfirmReindex = false);

public interface IAiProviderCatalog
{
    Task<SystemSettingsCapabilities> GetCapabilitiesAsync(CancellationToken ct = default);
}

public interface ISystemSettingsProvider
{
    ValueTask<EffectiveOcrSettings> GetCurrentAsync(CancellationToken ct = default);
    ValueTask<string?> GetActiveEmbeddingSignatureAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(null);
    /// <summary>
    /// Returns the persisted ActiveEmbeddingSignature from the 5s settings cache, preserving null when unset
    /// so legacy documents with EmbeddingSignature == null remain searchable.
    /// </summary>
    ValueTask<string?> GetPersistedActiveEmbeddingSignatureAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(null);
    ValueTask<DateTimeOffset?> GetAdminTokensNotBeforeUtcAsync(CancellationToken ct = default) => ValueTask.FromResult<DateTimeOffset?>(null);
    Task<DateTimeOffset> RevokeAdminTokensAsync(CancellationToken ct = default) => Task.FromResult(DateTimeOffset.UtcNow);
    Task<SystemSettingsSnapshot> GetSnapshotAsync(CancellationToken ct = default);
    Task<SystemSettingsSnapshot> UpdateAsync(SystemSettingsPatch patch, CancellationToken ct = default);
    Task<SystemSettingsSnapshot> ResetToDefaultsAsync(CancellationToken ct = default);
    Task<SystemSettingsSnapshot> ResetToDefaultsAsync(bool confirmReindex, CancellationToken ct = default) => ResetToDefaultsAsync(ct);
    void Invalidate();
}

public sealed record ReembedBatchResult(
    string ActiveEmbeddingSignature,
    int ProcessedDocuments,
    int UpdatedDocuments,
    int SkippedDocuments,
    int FailedDocuments,
    int RemainingPendingCount,
    IReadOnlyList<string> Errors);

public interface IReembedService
{
    Task<ReembedBatchResult> ReembedPendingAsync(int maxDocuments = 10, CancellationToken ct = default);
}
