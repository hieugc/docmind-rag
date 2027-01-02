using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.AI;
using Microsoft.Extensions.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    TimeProvider timeProvider,
    IOptions<ChatModelOptions>? chatOptions = null,
    IOptions<ProvidersOptions>? providersOptions = null,
    IOptions<RagOptions>? ragOptions = null,
    IAiProviderCatalog? providerCatalog = null,
    ILogger<PostgresSystemSettingsProvider>? logger = null) : ISystemSettingsProvider
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private CachedOverrides? _cache;

    private sealed record CachedOverrides(
        SystemSettingsOverrides Overrides,
        DateTimeOffset? UpdatedAtUtc,
        DateTimeOffset ExpiresAtUtc,
        string? ActiveEmbeddingSignature = null,
        int PendingReindexCount = 0,
        DateTimeOffset? AdminTokensNotBeforeUtc = null);

    public async ValueTask<EffectiveOcrSettings> GetCurrentAsync(CancellationToken ct = default)
    {
        var loaded = await LoadCachedAsync(ct);
        return Merge(GetDefaults(), loaded.Overrides);
    }

    public async ValueTask<string?> GetPersistedActiveEmbeddingSignatureAsync(CancellationToken ct = default)
    {
        var loaded = await LoadCachedAsync(ct);
        return string.IsNullOrWhiteSpace(loaded.ActiveEmbeddingSignature) ? null : loaded.ActiveEmbeddingSignature;
    }

    public async ValueTask<DateTimeOffset?> GetAdminTokensNotBeforeUtcAsync(CancellationToken ct = default)
    {
        var loaded = await LoadCachedAsync(ct);
        return loaded.AdminTokensNotBeforeUtc;
    }

    public async Task<DateTimeOffset> RevokeAdminTokensAsync(CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var entity = await db.SystemSettings.FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, ct);
        if (entity is null)
        {
            entity = new SystemSettings { Id = SystemSettings.SingletonId };
            db.SystemSettings.Add(entity);
        }
        entity.AdminTokensNotBeforeUtc = now;
        entity.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);
        Invalidate();
        return now;
    }

    public async ValueTask<string?> GetActiveEmbeddingSignatureAsync(CancellationToken ct = default)
    {
        var loaded = await LoadCachedAsync(ct);
        if (!string.IsNullOrWhiteSpace(loaded.ActiveEmbeddingSignature))
            return loaded.ActiveEmbeddingSignature;
        var merged = Merge(GetDefaults(), loaded.Overrides);
        var resolved = ResolvedEmbeddingSettings.Resolve(
            aiOptions.Value, embeddingOptions.Value, providersOptions?.Value,
            merged.EmbeddingProvider, merged.EmbeddingModel);
        return EmbeddingSignatureFormatter.Format(
            resolved.Provider, resolved.Model, resolved.Dimensions, embeddingOptions.Value.ContextualPrefix);
    }

    public async Task<SystemSettingsSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        var loaded = await LoadCachedAsync(ct);
        var defaults = GetDefaults();
        var merged = Merge(defaults, loaded.Overrides);
        var capabilities = providerCatalog is not null
            ? await providerCatalog.GetCapabilitiesAsync(ct)
            : null;
        var resolvedEmb = ResolvedEmbeddingSettings.Resolve(
            aiOptions.Value, embeddingOptions.Value, providersOptions?.Value,
            merged.EmbeddingProvider, merged.EmbeddingModel);
        var activeSignature = !string.IsNullOrWhiteSpace(loaded.ActiveEmbeddingSignature)
            ? loaded.ActiveEmbeddingSignature
            : EmbeddingSignatureFormatter.Format(
                resolvedEmb.Provider, resolvedEmb.Model, resolvedEmb.Dimensions, embeddingOptions.Value.ContextualPrefix);
        return new SystemSettingsSnapshot(
            merged,
            defaults,
            loaded.Overrides,
            BuildBaseline(),
            loaded.UpdatedAtUtc,
            capabilities,
            activeSignature,
            loaded.PendingReindexCount);
    }

    private static async Task ValidateEmbeddingAsync(ResolvedEmbeddingSettings candidate, IServiceProvider services,
        DocMindDbContext db, CancellationToken ct)
    {
        var column = db.Model.FindEntityType(typeof(DocumentChunkEntity))!.FindProperty(nameof(DocumentChunkEntity.Embedding))!;
        var expected = column.GetColumnType();
        var actual = candidate.Dimensions;
        var nativeSmall = candidate.Provider == "OpenAI" && candidate.Model == EmbeddingOptions.CheapestOpenAiModel
            && (string.IsNullOrWhiteSpace(candidate.BaseUrl) || candidate.BaseUrl.TrimEnd('/') == "https://api.openai.com/v1");
        if (nativeSmall && !candidate.RequestDimensions) actual = 1536;
        if (expected != $"vector({candidate.Dimensions})")
            throw new InvalidOperationException($"Configured embedding dimensions must match {expected}.");
        if (!candidate.IsMock && !nativeSmall)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                var generator = services.GetRequiredService<AiModelRouter>().GetEmbeddingGenerator(candidate);
                var probe = await generator.GenerateAsync(["dimension check"], cancellationToken: timeout.Token);
                actual = probe.Single().Vector.Length;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException("Could not verify the proposed embedding model dimensions.");
            }
        }
        if (expected != $"vector({actual})" || candidate.Dimensions != actual)
            throw new InvalidOperationException($"Embedding dimension {actual} does not match the configured database type {expected}.");
    }

    public async Task<SystemSettingsSnapshot> UpdateAsync(SystemSettingsPatch patch, CancellationToken ct = default)
    {
        var normalized = NormalizePatch(patch);
        ValidatePatch(normalized);

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var entity = await db.SystemSettings.FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, ct);
        if (entity is null)
        {
            entity = new SystemSettings { Id = SystemSettings.SingletonId };
            db.SystemSettings.Add(entity);
        }

        if (normalized.RenderScalePx.IsSet) entity.RenderScalePx = normalized.RenderScalePx.Value;
        if (normalized.PopplerTimeoutSeconds.IsSet) entity.PopplerTimeoutSeconds = normalized.PopplerTimeoutSeconds.Value;
        if (normalized.LayoutConfidenceThreshold.IsSet) entity.LayoutConfidenceThreshold = normalized.LayoutConfidenceThreshold.Value;
        if (normalized.RegionCropPaddingPx.IsSet) entity.RegionCropPaddingPx = normalized.RegionCropPaddingPx.Value;
        if (normalized.MaxRegionsPerBatch.IsSet) entity.MaxRegionsPerBatch = normalized.MaxRegionsPerBatch.Value;
        if (normalized.MaxRegionsPerPage.IsSet) entity.MaxRegionsPerPage = normalized.MaxRegionsPerPage.Value;
        if (normalized.NeedsReviewThreshold.IsSet) entity.NeedsReviewThreshold = normalized.NeedsReviewThreshold.Value;
        if (normalized.VisionOcrTimeoutSeconds.IsSet) entity.VisionOcrTimeoutSeconds = normalized.VisionOcrTimeoutSeconds.Value;
        if (normalized.MaxOcrParallelism.IsSet) entity.MaxOcrParallelism = normalized.MaxOcrParallelism.Value;
        if (normalized.MaxOcrPagesPerFile.IsSet) entity.MaxOcrPagesPerFile = normalized.MaxOcrPagesPerFile.Value;
        if (normalized.MaxOcrPagesPerDay.IsSet) entity.MaxOcrPagesPerDay = normalized.MaxOcrPagesPerDay.Value;
        if (normalized.InspectorListLimit.IsSet) entity.InspectorListLimit = normalized.InspectorListLimit.Value;
        if (normalized.MaxDiagnosticsBytes.IsSet) entity.MaxDiagnosticsBytes = normalized.MaxDiagnosticsBytes.Value;
        if (normalized.DefaultMaxDocumentsPerAccount.IsSet) entity.DefaultMaxDocumentsPerAccount = normalized.DefaultMaxDocumentsPerAccount.Value;
        if (normalized.OcrProvider.IsSet) entity.OcrProvider = normalized.OcrProvider.Value;
        if (normalized.OcrModel.IsSet) entity.OcrModel = normalized.OcrModel.Value;
        if (normalized.ChatProvider.IsSet) entity.ChatProvider = normalized.ChatProvider.Value;
        if (normalized.ChatModel.IsSet) entity.ChatModel = normalized.ChatModel.Value;
        if (normalized.ChatContextWindowTokens.IsSet) entity.ChatContextWindowTokens = normalized.ChatContextWindowTokens.Value;
        if (normalized.ChatMaxOutputTokens.IsSet) entity.ChatMaxOutputTokens = normalized.ChatMaxOutputTokens.Value;
        if (normalized.FullContextMaxTokens.IsSet) entity.FullContextMaxTokens = normalized.FullContextMaxTokens.Value;
        if (normalized.EmbeddingProvider.IsSet) entity.EmbeddingProvider = normalized.EmbeddingProvider.Value;
        if (normalized.EmbeddingModel.IsSet) entity.EmbeddingModel = normalized.EmbeddingModel.Value;

        if (normalized.EmbeddingModel.IsSet || normalized.EmbeddingProvider.IsSet)
        {
            var candidate = ResolvedEmbeddingSettings.Resolve(aiOptions.Value, embeddingOptions.Value, providersOptions?.Value,
                entity.EmbeddingProvider, entity.EmbeddingModel);
            await ValidateEmbeddingAsync(candidate, scope.ServiceProvider, db, ct);
            var newSig = EmbeddingSignatureFormatter.Format(
                candidate.Provider, candidate.Model, candidate.Dimensions, embeddingOptions.Value.ContextualPrefix);
            var hasMismatchedDocs = await db.Documents.IgnoreQueryFilters()
                .AnyAsync(d => d.IsActive && d.DeletedFromWorkspaceAtUtc == null
                    && d.Status == DocumentStatus.Indexed
                    && (d.EmbeddingSignature == null || d.EmbeddingSignature != newSig), ct);
            if (hasMismatchedDocs && !normalized.ConfirmReindex)
            {
                throw new InvalidOperationException(
                    "Switching embedding model requires confirmReindex=true because existing indexed documents use a different vector space.");
            }
            entity.ActiveEmbeddingSignature = newSig;
        }

        entity.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);

        Invalidate();
        return await GetSnapshotAsync(ct);
    }

    public Task<SystemSettingsSnapshot> ResetToDefaultsAsync(CancellationToken ct = default)
        => ResetToDefaultsAsync(confirmReindex: false, ct);

    public async Task<SystemSettingsSnapshot> ResetToDefaultsAsync(bool confirmReindex, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var entity = await db.SystemSettings.FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, ct);
        if (entity is not null)
        {
            var baseline = ResolvedEmbeddingSettings.Resolve(aiOptions.Value, embeddingOptions.Value, providersOptions?.Value);
            await ValidateEmbeddingAsync(baseline, scope.ServiceProvider, db, ct);
            var baselineSig = EmbeddingSignatureFormatter.Format(
                baseline.Provider, baseline.Model, baseline.Dimensions, embeddingOptions.Value.ContextualPrefix);
            var embeddingChanged = !string.IsNullOrWhiteSpace(entity.EmbeddingProvider)
                || !string.IsNullOrWhiteSpace(entity.EmbeddingModel)
                || (!string.IsNullOrWhiteSpace(entity.ActiveEmbeddingSignature)
                    && !string.Equals(entity.ActiveEmbeddingSignature, baselineSig, StringComparison.Ordinal));
            if (embeddingChanged && !confirmReindex)
            {
                var hasMismatchedDocs = await db.Documents.IgnoreQueryFilters()
                    .AnyAsync(d => d.IsActive && d.DeletedFromWorkspaceAtUtc == null
                        && d.Status == DocumentStatus.Indexed
                        && (d.EmbeddingSignature == null || d.EmbeddingSignature != baselineSig), ct);
                if (hasMismatchedDocs)
                {
                    throw new InvalidOperationException(
                        "Resetting embedding settings requires confirmReindex=true because existing indexed documents use a different vector space.");
                }
            }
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
            entity.OcrProvider = null;
            entity.OcrModel = null;
            entity.ChatProvider = null;
            entity.ChatModel = null;
            entity.ChatContextWindowTokens = null;
            entity.ChatMaxOutputTokens = null;
            entity.FullContextMaxTokens = null;
            entity.EmbeddingProvider = null;
            entity.EmbeddingModel = null;
            entity.ActiveEmbeddingSignature = baselineSig;
            // Preserve AdminTokensNotBeforeUtc across settings resets so logged-out admin sessions stay revoked.
            entity.UpdatedAtUtc = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }

        Invalidate();
        return await GetSnapshotAsync(ct);
    }

    public void Invalidate() => Volatile.Write(ref _cache, null);

    private string? RemapWithWarning(string field, string? model, string? provider)
    {
        if (!DeprecatedModelRemapper.IsDeprecated(model))
            return model;
        var remapped = DeprecatedModelRemapper.Remap(model, provider);
        logger?.LogWarning("Deprecated {Field} '{OldModel}' remapped to '{NewModel}'.", field, model, remapped);
        return remapped;
    }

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
            var remappedOcrModel = RemapWithWarning("OcrModel", row?.OcrModel, row?.OcrProvider);
            var remappedChatModel = RemapWithWarning("ChatModel", row?.ChatModel, row?.ChatProvider);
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
                    row.DefaultMaxDocumentsPerAccount,
                    row.OcrProvider,
                    remappedOcrModel,
                    row.ChatProvider,
                    remappedChatModel,
                    row.ChatContextWindowTokens,
                    row.ChatMaxOutputTokens,
                    row.FullContextMaxTokens,
                    row.EmbeddingProvider,
                    row.EmbeddingModel);

            var pendingReindexCount = row?.ActiveEmbeddingSignature is { Length: > 0 } sig
                ? await db.Documents.IgnoreQueryFilters()
                    .CountAsync(d => d.IsActive && d.DeletedFromWorkspaceAtUtc == null
                        && d.Status == DocumentStatus.Indexed
                        && (d.EmbeddingSignature == null || d.EmbeddingSignature != sig), ct)
                : 0;

            var refreshed = new CachedOverrides(
                overrides,
                row?.UpdatedAtUtc,
                now + CacheTtl,
                row?.ActiveEmbeddingSignature,
                pendingReindexCount,
                row?.AdminTokensNotBeforeUtc);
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
        var providers = providersOptions?.Value;
        var chatCfg = chatOptions?.Value ?? new ChatModelOptions();
        var rag = ragOptions?.Value;
        var ocrResolved = ResolvedChatSettings.ResolveOcr(aiOptions.Value, providers);
        var chatResolved = ResolvedChatSettings.ResolveChat(aiOptions.Value, chatCfg, providers);
        var embResolved = ResolvedEmbeddingSettings.Resolve(aiOptions.Value, embeddingOptions.Value, providers);
        var defaultFullCtx = Math.Max(0, rag?.FullContextMaxTokens ?? configuration.GetValue("Rag:FullContextMaxTokens", 40000));
        var defaultMaxOut = rag?.ChatMaxOutputTokens ?? chatResolved.MaxOutputTokens;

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
            Math.Clamp(opts.MaxOcrPagesPerFile, 0, 500),
            Math.Clamp(opts.MaxOcrPagesPerDay, 1, 10000),
            Math.Clamp(opts.InspectorListLimit, 1, 1000),
            Math.Clamp(opts.MaxDiagnosticsBytes, 262_144L, 33_554_432L),
            Math.Clamp(opts.DefaultMaxDocumentsPerAccount, 1, 1000),
            ocrResolved.Provider,
            ocrResolved.Model,
            chatResolved.Provider,
            chatResolved.Model,
            chatResolved.ContextWindowTokens,
            defaultMaxOut,
            defaultFullCtx,
            embResolved.Provider,
            embResolved.Model);
    }

    private EffectiveOcrSettings Merge(EffectiveOcrSettings defaults, SystemSettingsOverrides o)
    {
        var providers = providersOptions?.Value;
        var ocr = !string.IsNullOrWhiteSpace(o.OcrProvider) || !string.IsNullOrWhiteSpace(o.OcrModel)
            ? ResolvedChatSettings.ResolveOcr(aiOptions.Value, providers, o.OcrProvider, o.OcrModel)
            : null;
        var chat = !string.IsNullOrWhiteSpace(o.ChatProvider) || !string.IsNullOrWhiteSpace(o.ChatModel)
            ? ResolvedChatSettings.ResolveChat(aiOptions.Value, chatOptions?.Value ?? new ChatModelOptions(), providers, o.ChatProvider, o.ChatModel)
            : null;
        var emb = !string.IsNullOrWhiteSpace(o.EmbeddingProvider) || !string.IsNullOrWhiteSpace(o.EmbeddingModel)
            ? ResolvedEmbeddingSettings.Resolve(aiOptions.Value, embeddingOptions.Value, providers, o.EmbeddingProvider, o.EmbeddingModel)
            : null;

        return new EffectiveOcrSettings(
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
            o.DefaultMaxDocumentsPerAccount ?? defaults.DefaultMaxDocumentsPerAccount,
            ocr?.Provider ?? defaults.OcrProvider,
            ocr?.Model ?? defaults.OcrModel,
            chat?.Provider ?? defaults.ChatProvider,
            chat?.Model ?? defaults.ChatModel,
            o.ChatContextWindowTokens ?? defaults.ChatContextWindowTokens,
            o.ChatMaxOutputTokens ?? defaults.ChatMaxOutputTokens,
            o.FullContextMaxTokens ?? defaults.FullContextMaxTokens,
            emb?.Provider ?? defaults.EmbeddingProvider,
            emb?.Model ?? defaults.EmbeddingModel);
    }

    private SystemSettingsBaseline BuildBaseline()
    {
        var ai = aiOptions.Value;
        var providers = providersOptions?.Value;
        var ocr = ResolvedChatSettings.ResolveOcr(ai, providers);
        var chat = ResolvedChatSettings.ResolveChat(ai, chatOptions?.Value ?? new ChatModelOptions(), providers);
        var emb = ResolvedEmbeddingSettings.Resolve(ai, embeddingOptions.Value, providers);
        var opts = ingestionOptions.Value;
        var ragFull = Math.Max(0, ragOptions?.Value.FullContextMaxTokens ?? configuration.GetValue("Rag:FullContextMaxTokens", 40000));
        return new SystemSettingsBaseline(
            ocr.Provider,
            chat.Model,
            emb.Provider,
            emb.Model,
            emb.Dimensions,
            embeddingOptions.Value.ContextualPrefix,
            opts.ChunkMaxChars,
            opts.ChunkOverlapChars,
            ragFull,
            opts.LayoutModelPath,
            authOptions.Value.Mode,
            apiOptions.Value.MaxUploadBytes,
            Math.Clamp(opts.PopplerConcurrency, 1, 4),
            ocr.Provider,
            ocr.Model,
            chat.Provider,
            chat.ContextWindowTokens,
            ragOptions?.Value.ChatMaxOutputTokens ?? chat.MaxOutputTokens);
    }

    private static SystemSettingsPatch NormalizePatch(SystemSettingsPatch p) => p with
    {
        OcrProvider = NormalizeProviderPatch(p.OcrProvider),
        OcrModel = NormalizeStringPatch(p.OcrModel),
        ChatProvider = NormalizeProviderPatch(p.ChatProvider),
        ChatModel = NormalizeStringPatch(p.ChatModel),
        EmbeddingProvider = NormalizeProviderPatch(p.EmbeddingProvider),
        EmbeddingModel = NormalizeStringPatch(p.EmbeddingModel)
    };

    private static OptionalPatch<string?> NormalizeStringPatch(OptionalPatch<string?> patch)
    {
        if (!patch.IsSet) return patch;
        var trimmed = patch.Value?.Trim();
        return OptionalPatch<string?>.Set(string.IsNullOrEmpty(trimmed) ? null : trimmed);
    }

    private static OptionalPatch<string?> NormalizeProviderPatch(OptionalPatch<string?> patch)
    {
        if (!patch.IsSet) return patch;
        var trimmed = patch.Value?.Trim();
        return OptionalPatch<string?>.Set(string.IsNullOrEmpty(trimmed) ? null : ResolvedChatSettings.CanonicalProviderName(trimmed));
    }

    private void ValidatePatch(SystemSettingsPatch p)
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
        if (p.ChatContextWindowTokens is { IsSet: true, Value: int ctxWin } && ctxWin != 0 && ctxWin is < 512 or > 2_000_000)
            throw new InvalidOperationException("ChatContextWindowTokens must be 0 (auto) or between 512 and 2000000.");
        if (p.ChatMaxOutputTokens is { IsSet: true, Value: int maxOut } && maxOut is < 16 or > 65_536)
            throw new InvalidOperationException("ChatMaxOutputTokens must be between 16 and 65536.");
        if (p.FullContextMaxTokens is { IsSet: true, Value: int fullCtx } && fullCtx is < 0 or > 1_000_000)
            throw new InvalidOperationException("FullContextMaxTokens must be between 0 and 1000000.");

        ValidateProviderAndModel("OCR", p.OcrProvider, p.OcrModel);
        ValidateProviderAndModel("Chat", p.ChatProvider, p.ChatModel);
        ValidateProviderAndModel("Embedding", p.EmbeddingProvider, p.EmbeddingModel);
    }

    private void ValidateProviderAndModel(string role, OptionalPatch<string?> providerPatch, OptionalPatch<string?> modelPatch)
    {
        if (modelPatch is { IsSet: true, Value.Length: > 128 })
            throw new InvalidOperationException($"{role}Model must be 128 characters or fewer.");

        if (providerPatch is not { IsSet: true, Value: string provider })
            return;

        if (provider is not ("Mock" or "OpenAI" or "Gemini" or "Ollama"))
            throw new InvalidOperationException($"{role}Provider must be Mock, OpenAI, Gemini, or Ollama.");

        if (provider == "Mock")
            return;

        var providers = providersOptions?.Value;
        string? effectiveBaseUrl;
        bool isMock;
        switch (role)
        {
            case "OCR":
                var ocrRes = ResolvedChatSettings.ResolveOcr(aiOptions.Value, providers, provider, modelPatch.Value);
                isMock = ocrRes.IsMock;
                effectiveBaseUrl = ocrRes.BaseUrl;
                break;
            case "Chat":
                var chatRes = ResolvedChatSettings.ResolveChat(aiOptions.Value, chatOptions?.Value ?? new ChatModelOptions(), providers, provider, modelPatch.Value);
                isMock = chatRes.IsMock;
                effectiveBaseUrl = chatRes.BaseUrl;
                break;
            case "Embedding":
                var embRes = ResolvedEmbeddingSettings.Resolve(aiOptions.Value, embeddingOptions.Value, providers, provider, modelPatch.Value);
                isMock = embRes.IsMock;
                effectiveBaseUrl = embRes.BaseUrl;
                break;
            default:
                isMock = true;
                effectiveBaseUrl = null;
                break;
        }
        if (isMock)
            throw new InvalidOperationException($"{role} provider '{provider}' requires an API key in Providers:{provider}:ApiKey or .env.local.");
        LocalEndpointGuard.EnsureAllowedProvider(aiOptions.Value.LocalOnly, role, provider, isMock, effectiveBaseUrl);
    }
}
