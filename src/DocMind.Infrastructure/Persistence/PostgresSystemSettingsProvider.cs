using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Persistence;

public sealed class PostgresSystemSettingsProvider(
    IServiceScopeFactory scopeFactory,
    IOptions<IngestionOptions> ingestionOptions,
    IOptions<AiOptions> aiOptions,
    IOptions<EmbeddingOptions> embeddingOptions,
    IOptions<AuthOptions> authOptions,
    IOptions<ApiOptions> apiOptions,
    IConfiguration configuration,
    TimeProvider timeProvider) : ISystemSettingsProvider
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private CachedOverrides? _cache;

    private sealed record CachedOverrides(SystemSettingsOverrides Overrides, DateTimeOffset? UpdatedAtUtc, DateTimeOffset ExpiresAtUtc);

    public async ValueTask<EffectiveOcrSettings> GetCurrentAsync(CancellationToken ct = default)
    {
        var loaded = await LoadCachedAsync(ct);
        return Merge(GetDefaults(), loaded.Overrides);
    }

    public async Task<SystemSettingsSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        var loaded = await LoadCachedAsync(ct);
        var defaults = GetDefaults();
        return new SystemSettingsSnapshot(
            Merge(defaults, loaded.Overrides),
            defaults,
            loaded.Overrides,
            BuildBaseline(),
            loaded.UpdatedAtUtc);
    }

    public async Task<SystemSettingsSnapshot> UpdateAsync(SystemSettingsPatch patch, CancellationToken ct = default)
    {
        ValidatePatch(patch);

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var entity = await db.SystemSettings.FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, ct);
        if (entity is null)
        {
            entity = new SystemSettings { Id = SystemSettings.SingletonId };
            db.SystemSettings.Add(entity);
        }

        if (patch.RenderScalePx.IsSet) entity.RenderScalePx = patch.RenderScalePx.Value;
        if (patch.PopplerTimeoutSeconds.IsSet) entity.PopplerTimeoutSeconds = patch.PopplerTimeoutSeconds.Value;
        if (patch.LayoutConfidenceThreshold.IsSet) entity.LayoutConfidenceThreshold = patch.LayoutConfidenceThreshold.Value;
        if (patch.RegionCropPaddingPx.IsSet) entity.RegionCropPaddingPx = patch.RegionCropPaddingPx.Value;
        if (patch.MaxRegionsPerBatch.IsSet) entity.MaxRegionsPerBatch = patch.MaxRegionsPerBatch.Value;
        if (patch.MaxRegionsPerPage.IsSet) entity.MaxRegionsPerPage = patch.MaxRegionsPerPage.Value;
        if (patch.NeedsReviewThreshold.IsSet) entity.NeedsReviewThreshold = patch.NeedsReviewThreshold.Value;
        if (patch.VisionOcrTimeoutSeconds.IsSet) entity.VisionOcrTimeoutSeconds = patch.VisionOcrTimeoutSeconds.Value;
        if (patch.MaxOcrParallelism.IsSet) entity.MaxOcrParallelism = patch.MaxOcrParallelism.Value;
        if (patch.MaxOcrPagesPerFile.IsSet) entity.MaxOcrPagesPerFile = patch.MaxOcrPagesPerFile.Value;
        if (patch.MaxOcrPagesPerDay.IsSet) entity.MaxOcrPagesPerDay = patch.MaxOcrPagesPerDay.Value;
        if (patch.InspectorListLimit.IsSet) entity.InspectorListLimit = patch.InspectorListLimit.Value;
        if (patch.MaxDiagnosticsBytes.IsSet) entity.MaxDiagnosticsBytes = patch.MaxDiagnosticsBytes.Value;
        if (patch.DefaultMaxDocumentsPerAccount.IsSet) entity.DefaultMaxDocumentsPerAccount = patch.DefaultMaxDocumentsPerAccount.Value;

        entity.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);

        Invalidate();
        return await GetSnapshotAsync(ct);
    }

    public async Task<SystemSettingsSnapshot> ResetToDefaultsAsync(CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var entity = await db.SystemSettings.FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, ct);
        if (entity is not null)
        {
            entity.RenderScalePx = null;
            entity.PopplerTimeoutSeconds = null;
            entity.LayoutConfidenceThreshold = null;
            entity.RegionCropPaddingPx = null;
            entity.MaxRegionsPerBatch = null;
            entity.MaxRegionsPerPage = null;
            entity.NeedsReviewThreshold = null;
            entity.VisionOcrTimeoutSeconds = null;
            entity.MaxOcrParallelism = null;
            entity.MaxOcrPagesPerFile = null;
            entity.MaxOcrPagesPerDay = null;
            entity.InspectorListLimit = null;
            entity.MaxDiagnosticsBytes = null;
            entity.DefaultMaxDocumentsPerAccount = null;
            entity.UpdatedAtUtc = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }

        Invalidate();
        return await GetSnapshotAsync(ct);
    }

    public void Invalidate() => Volatile.Write(ref _cache, null);

    private async Task<CachedOverrides> LoadCachedAsync(CancellationToken ct)
    {
        var existing = Volatile.Read(ref _cache);
        var now = timeProvider.GetUtcNow();
        if (existing is not null && existing.ExpiresAtUtc > now)
            return existing;

        await _loadLock.WaitAsync(ct);
        try
        {
            existing = _cache;
            now = timeProvider.GetUtcNow();
            if (existing is not null && existing.ExpiresAtUtc > now)
                return existing;

            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetService<DocMindDbContext>();
            if (db is null)
            {
                var empty = new CachedOverrides(new SystemSettingsOverrides(), null, now + CacheTtl);
                Volatile.Write(ref _cache, empty);
                return empty;
            }

            var row = await db.SystemSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, ct);
            var overrides = row is null
                ? new SystemSettingsOverrides()
                : new SystemSettingsOverrides(
                    row.RenderScalePx,
                    row.PopplerTimeoutSeconds,
                    row.LayoutConfidenceThreshold,
                    row.RegionCropPaddingPx,
                    row.MaxRegionsPerBatch,
                    row.MaxRegionsPerPage,
                    row.NeedsReviewThreshold,
                    row.VisionOcrTimeoutSeconds,
                    row.MaxOcrParallelism,
                    row.MaxOcrPagesPerFile,
                    row.MaxOcrPagesPerDay,
                    row.InspectorListLimit,
                    row.MaxDiagnosticsBytes,
                    row.DefaultMaxDocumentsPerAccount);

            var refreshed = new CachedOverrides(overrides, row?.UpdatedAtUtc, now + CacheTtl);
            Volatile.Write(ref _cache, refreshed);
            return refreshed;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private EffectiveOcrSettings GetDefaults()
    {
        var opts = ingestionOptions.Value;
        return new EffectiveOcrSettings(
            Math.Clamp(opts.RenderScalePx, 800, 4000),
            Math.Clamp(opts.PopplerTimeoutSeconds, 5, 120),
            Math.Clamp(opts.LayoutConfidenceThreshold, 0.05, 0.95),
            Math.Clamp(opts.RegionCropPaddingPx, 0, 200),
            Math.Clamp(opts.MaxRegionsPerBatch, 1, OcrPageProcessor.MaxImages),
            Math.Clamp(opts.MaxRegionsPerPage, 10, 2000),
            Math.Clamp(opts.NeedsReviewThreshold, 0.05, 0.99),
            Math.Clamp(opts.VisionOcrTimeoutSeconds, 5, 300),
            Math.Clamp(opts.MaxOcrParallelism, 1, 4),
            Math.Clamp(opts.MaxOcrPagesPerFile, 1, 500),
            Math.Clamp(opts.MaxOcrPagesPerDay, 1, 10000),
            Math.Clamp(opts.InspectorListLimit, 1, 1000),
            Math.Clamp(opts.MaxDiagnosticsBytes, 262_144L, 33_554_432L),
            Math.Clamp(opts.DefaultMaxDocumentsPerAccount, 1, 1000));
    }

    private static EffectiveOcrSettings Merge(EffectiveOcrSettings defaults, SystemSettingsOverrides o)
        => new(
            o.RenderScalePx ?? defaults.RenderScalePx,
            o.PopplerTimeoutSeconds ?? defaults.PopplerTimeoutSeconds,
            o.LayoutConfidenceThreshold ?? defaults.LayoutConfidenceThreshold,
            o.RegionCropPaddingPx ?? defaults.RegionCropPaddingPx,
            o.MaxRegionsPerBatch ?? defaults.MaxRegionsPerBatch,
            o.MaxRegionsPerPage ?? defaults.MaxRegionsPerPage,
            o.NeedsReviewThreshold ?? defaults.NeedsReviewThreshold,
            o.VisionOcrTimeoutSeconds ?? defaults.VisionOcrTimeoutSeconds,
            o.MaxOcrParallelism ?? defaults.MaxOcrParallelism,
            o.MaxOcrPagesPerFile ?? defaults.MaxOcrPagesPerFile,
            o.MaxOcrPagesPerDay ?? defaults.MaxOcrPagesPerDay,
            o.InspectorListLimit ?? defaults.InspectorListLimit,
            o.MaxDiagnosticsBytes ?? defaults.MaxDiagnosticsBytes,
            o.DefaultMaxDocumentsPerAccount ?? defaults.DefaultMaxDocumentsPerAccount);

    private SystemSettingsBaseline BuildBaseline()
    {
        var ai = aiOptions.Value;
        var emb = ResolvedEmbeddingSettings.Resolve(ai, embeddingOptions.Value);
        var opts = ingestionOptions.Value;
        var isMockAi = ai.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(ai.ApiKey);
        return new SystemSettingsBaseline(
            isMockAi ? "Mock" : ai.Provider,
            isMockAi ? "Mock" : ai.ChatModel,
            emb.Provider,
            emb.Model,
            emb.Dimensions,
            embeddingOptions.Value.ContextualPrefix,
            opts.ChunkMaxChars,
            opts.ChunkOverlapChars,
            Math.Max(0, configuration.GetValue("Rag:FullContextMaxTokens", 40000)),
            opts.LayoutModelPath,
            authOptions.Value.Mode,
            apiOptions.Value.MaxUploadBytes,
            Math.Clamp(opts.PopplerConcurrency, 1, 4));
    }

    private static void ValidatePatch(SystemSettingsPatch p)
    {
        if (p.RenderScalePx is { IsSet: true, Value: int rs } && rs is < 800 or > 4000)
            throw new InvalidOperationException("RenderScalePx must be between 800 and 4000.");
        if (p.PopplerTimeoutSeconds is { IsSet: true, Value: int pt } && pt is < 5 or > 120)
            throw new InvalidOperationException("PopplerTimeoutSeconds must be between 5 and 120.");
        if (p.LayoutConfidenceThreshold is { IsSet: true, Value: double lc } && (!double.IsFinite(lc) || lc is < 0.05 or > 0.95))
            throw new InvalidOperationException("LayoutConfidenceThreshold must be between 0.05 and 0.95.");
        if (p.RegionCropPaddingPx is { IsSet: true, Value: int pad } && pad is < 0 or > 200)
            throw new InvalidOperationException("RegionCropPaddingPx must be between 0 and 200.");
        if (p.MaxRegionsPerBatch is { IsSet: true, Value: int batch } && batch is < 1 or > OcrPageProcessor.MaxImages)
            throw new InvalidOperationException($"MaxRegionsPerBatch must be between 1 and {OcrPageProcessor.MaxImages}.");
        if (p.MaxRegionsPerPage is { IsSet: true, Value: int perPage } && perPage is < 10 or > 2000)
            throw new InvalidOperationException("MaxRegionsPerPage must be between 10 and 2000.");
        if (p.NeedsReviewThreshold is { IsSet: true, Value: double nr } && (!double.IsFinite(nr) || nr is < 0.05 or > 0.99))
            throw new InvalidOperationException("NeedsReviewThreshold must be between 0.05 and 0.99.");
        if (p.VisionOcrTimeoutSeconds is { IsSet: true, Value: int vt } && vt is < 5 or > 300)
            throw new InvalidOperationException("VisionOcrTimeoutSeconds must be between 5 and 300.");
        if (p.MaxOcrParallelism is { IsSet: true, Value: int par } && par is < 1 or > 4)
            throw new InvalidOperationException("MaxOcrParallelism must be between 1 and 4.");
        if (p.MaxOcrPagesPerFile is { IsSet: true, Value: int ppf } && ppf is < 1 or > 500)
            throw new InvalidOperationException("MaxOcrPagesPerFile must be between 1 and 500.");
        if (p.MaxOcrPagesPerDay is { IsSet: true, Value: int ppd } && ppd is < 1 or > 10000)
            throw new InvalidOperationException("MaxOcrPagesPerDay must be between 1 and 10000.");
        if (p.InspectorListLimit is { IsSet: true, Value: int limit } && limit is < 1 or > 1000)
            throw new InvalidOperationException("InspectorListLimit must be between 1 and 1000.");
        if (p.MaxDiagnosticsBytes is { IsSet: true, Value: long bytes } && bytes is < 262_144L or > 33_554_432L)
            throw new InvalidOperationException("MaxDiagnosticsBytes must be between 262144 and 33554432.");
        if (p.DefaultMaxDocumentsPerAccount is { IsSet: true, Value: int maxDocs } && maxDocs is < 1 or > 1000)
            throw new InvalidOperationException("DefaultMaxDocumentsPerAccount must be between 1 and 1000.");
    }
}
