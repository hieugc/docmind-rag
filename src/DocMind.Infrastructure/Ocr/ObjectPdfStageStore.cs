using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;

namespace DocMind.Infrastructure.Ocr;

public sealed class ObjectPdfStageStore(IObjectStorage objects) : IPdfStageStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<Stage1PageArtifact?> TryGetStage1PageAsync(
        Guid tenantId, string contentHash, int renderScalePx, int pageNumber, CancellationToken ct = default)
    {
        ValidateScope(tenantId, contentHash);
        var metaKey = Stage1MetaKey(tenantId, contentHash, renderScalePx, pageNumber);
        var artifact = await ReadJsonAsync<Stage1PageArtifact>(metaKey, ct);
        if (artifact is null || artifact.PageNumber != pageNumber || string.IsNullOrWhiteSpace(artifact.PngObjectKey))
            return null;
        if (!artifact.PngObjectKey.StartsWith(StageRoot(tenantId, contentHash), StringComparison.Ordinal))
            return null;

        var info = await objects.GetInfoAsync(artifact.PngObjectKey, ct);
        if (info is null || info.Length != artifact.PngByteLength)
            return null;

        var bytes = await ReadObjectBytesAsync(artifact.PngObjectKey, artifact.PngSha256, ct);
        return bytes is null ? null : artifact;
    }

    public async Task SaveStage1PageAsync(
        Guid tenantId, string contentHash, int renderScalePx, Stage1PageArtifact artifact, byte[] pagePng, CancellationToken ct = default)
    {
        ValidateScope(tenantId, contentHash);
        var pngKey = Stage1PngKey(tenantId, contentHash, renderScalePx, artifact.PageNumber);
        var metaKey = Stage1MetaKey(tenantId, contentHash, renderScalePx, artifact.PageNumber);
        var stored = artifact with
        {
            PngObjectKey = pngKey,
            PngSha256 = HashHex(pagePng),
            PngByteLength = pagePng.LongLength
        };

        await PutBytesAsync(pngKey, pagePng, "image/png", stored.PngSha256, ct);
        await PutJsonAsync(metaKey, stored, ct);
    }

    public Task<byte[]?> OpenStage1ImageAsync(Stage1PageArtifact artifact, CancellationToken ct = default)
        => ReadObjectBytesAsync(artifact.PngObjectKey, artifact.PngSha256, ct);

    public async Task<Stage2PageArtifact?> TryGetStage2PageAsync(
        Guid tenantId, string contentHash, string stage2ConfigHash, int pageNumber, CancellationToken ct = default)
    {
        ValidateScope(tenantId, contentHash);
        ValidateHashSegment(stage2ConfigHash, nameof(stage2ConfigHash));
        var metaKey = Stage2MetaKey(tenantId, contentHash, stage2ConfigHash, pageNumber);
        var artifact = await ReadJsonAsync<Stage2PageArtifact>(metaKey, ct);
        if (artifact is null || artifact.PageNumber != pageNumber)
            return null;

        var tenantPrefix = StageRoot(tenantId, contentHash);
        if (!artifact.PreviewObjectKey.StartsWith(tenantPrefix, StringComparison.Ordinal))
            return null;
        var previewInfo = await objects.GetInfoAsync(artifact.PreviewObjectKey, ct);
        if (previewInfo is null || previewInfo.Length != artifact.PreviewByteLength)
            return null;

        foreach (var region in artifact.KeptRegions)
        {
            if (!region.CropObjectKey.StartsWith(tenantPrefix, StringComparison.Ordinal))
                return null;
            var cropBytes = await ReadObjectBytesAsync(region.CropObjectKey, region.CropSha256, ct);
            if (cropBytes is null || cropBytes.LongLength != region.CropByteLength)
                return null;
        }

        return artifact;
    }

    public async Task SaveStage2PageAsync(
        Guid tenantId,
        string contentHash,
        string stage2ConfigHash,
        Stage2PageArtifact artifact,
        byte[] previewPng,
        IReadOnlyList<(string AssetName, byte[] CropPng)> crops,
        CancellationToken ct = default)
    {
        ValidateScope(tenantId, contentHash);
        ValidateHashSegment(stage2ConfigHash, nameof(stage2ConfigHash));

        var previewKey = Stage2PreviewKey(tenantId, contentHash, stage2ConfigHash, artifact.PageNumber);
        var previewSha = HashHex(previewPng);
        await PutBytesAsync(previewKey, previewPng, "image/png", previewSha, ct);

        var cropMap = crops.ToDictionary(c => c.AssetName, c => c.CropPng, StringComparer.Ordinal);
        var updatedRegions = new List<Stage2KeptRegion>(artifact.KeptRegions.Count);
        foreach (var region in artifact.KeptRegions)
        {
            if (!cropMap.TryGetValue(region.AssetName, out var cropBytes))
                throw new InvalidOperationException($"Missing crop payload '{region.AssetName}' for Stage 2 page {artifact.PageNumber}.");
            var cropKey = Stage2CropKey(tenantId, contentHash, stage2ConfigHash, artifact.PageNumber, region.AssetName);
            var cropSha = HashHex(cropBytes);
            await PutBytesAsync(cropKey, cropBytes, "image/png", cropSha, ct);
            updatedRegions.Add(region with
            {
                CropObjectKey = cropKey,
                CropSha256 = cropSha,
                CropByteLength = cropBytes.LongLength
            });
        }

        var stored = artifact with
        {
            PreviewObjectKey = previewKey,
            PreviewSha256 = previewSha,
            PreviewByteLength = previewPng.LongLength,
            KeptRegions = updatedRegions
        };
        await PutJsonAsync(Stage2MetaKey(tenantId, contentHash, stage2ConfigHash, artifact.PageNumber), stored, ct);
    }

    public async Task<byte[]?> ReadObjectBytesAsync(string objectKey, string? expectedSha256 = null, CancellationToken ct = default)
    {
        await using var read = await objects.OpenReadAsync(objectKey, ct: ct);
        if (read is null) return null;
        await using var buffer = new MemoryStream((int)Math.Clamp(read.Length, 0, 64 * 1024 * 1024));
        await read.Stream.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        if (!string.IsNullOrWhiteSpace(expectedSha256) &&
            !HashHex(bytes).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return bytes;
    }

    public async Task<Stage3PageArtifact?> TryGetStage3PageAsync(
        Guid tenantId, string contentHash, string stage3ConfigHash, int pageNumber, CancellationToken ct = default)
    {
        ValidateScope(tenantId, contentHash);
        ValidateHashSegment(stage3ConfigHash, nameof(stage3ConfigHash));
        var artifact = await ReadJsonAsync<Stage3PageArtifact>(Stage3PageKey(tenantId, contentHash, stage3ConfigHash, pageNumber), ct);
        return artifact is not null && artifact.PageNumber == pageNumber ? artifact : null;
    }

    public Task SaveStage3PageAsync(
        Guid tenantId, string contentHash, string stage3ConfigHash, Stage3PageArtifact artifact, CancellationToken ct = default)
    {
        ValidateScope(tenantId, contentHash);
        ValidateHashSegment(stage3ConfigHash, nameof(stage3ConfigHash));
        return PutJsonAsync(Stage3PageKey(tenantId, contentHash, stage3ConfigHash, artifact.PageNumber), artifact, ct);
    }

    public async Task<Stage3SegmentsManifest?> TryGetStage3ManifestAsync(
        Guid tenantId, string contentHash, string? stage3ConfigHash, bool allowLatestFallback, CancellationToken ct = default)
    {
        ValidateScope(tenantId, contentHash);
        if (!string.IsNullOrWhiteSpace(stage3ConfigHash))
        {
            ValidateHashSegment(stage3ConfigHash, nameof(stage3ConfigHash));
            var exact = await ReadJsonAsync<Stage3SegmentsManifest>(
                Stage3ManifestKey(tenantId, contentHash, stage3ConfigHash), ct);
            if (exact is not null) return exact;
        }

        if (!allowLatestFallback) return null;
        var latest = await ReadJsonAsync<LatestStagePointer>(Stage3LatestKey(tenantId, contentHash), ct);
        if (latest is null || string.IsNullOrWhiteSpace(latest.ConfigHash)) return null;
        return await ReadJsonAsync<Stage3SegmentsManifest>(
            Stage3ManifestKey(tenantId, contentHash, latest.ConfigHash), ct);
    }

    public async Task SaveStage3ManifestAsync(
        Guid tenantId, string contentHash, string stage3ConfigHash, Stage3SegmentsManifest manifest, CancellationToken ct = default)
    {
        ValidateScope(tenantId, contentHash);
        ValidateHashSegment(stage3ConfigHash, nameof(stage3ConfigHash));
        await PutJsonAsync(Stage3ManifestKey(tenantId, contentHash, stage3ConfigHash), manifest, ct);
        await PutJsonAsync(Stage3LatestKey(tenantId, contentHash),
            new LatestStagePointer(stage3ConfigHash, manifest.Stage2ConfigHash, manifest.TotalPages, manifest.CompletedAtUtc), ct);
    }

    public Task<Stage4EmbedManifest?> TryGetStage4Async(
        Guid tenantId, string contentHash, string stage4ConfigHash, CancellationToken ct = default)
    {
        ValidateScope(tenantId, contentHash);
        ValidateHashSegment(stage4ConfigHash, nameof(stage4ConfigHash));
        return ReadJsonAsync<Stage4EmbedManifest>(Stage4Key(tenantId, contentHash, stage4ConfigHash), ct);
    }

    public Task SaveStage4Async(
        Guid tenantId, string contentHash, string stage4ConfigHash, Stage4EmbedManifest manifest, CancellationToken ct = default)
    {
        ValidateScope(tenantId, contentHash);
        ValidateHashSegment(stage4ConfigHash, nameof(stage4ConfigHash));
        return PutJsonAsync(Stage4Key(tenantId, contentHash, stage4ConfigHash), manifest, ct);
    }

    public async Task InvalidateFromStageAsync(
        Guid tenantId, string contentHash, IngestionStage fromStage, CancellationToken ct = default, string? cacheOwnerKey = null)
    {
        ValidateScope(tenantId, contentHash);
        var root = StageRoot(tenantId, contentHash, cacheOwnerKey);
        if (fromStage == IngestionStage.Render)
        {
            await objects.DeletePrefixAsync(root, ct);
            return;
        }
        if (fromStage <= IngestionStage.Layout)
            await objects.DeletePrefixAsync(root + "layout/", ct);
        if (fromStage <= IngestionStage.Ocr)
            await objects.DeletePrefixAsync(root + "ocr/", ct);
        if (fromStage <= IngestionStage.Embed)
            await objects.DeletePrefixAsync(root + "embed/", ct);
    }

    public Task DeleteContentStagesAsync(Guid tenantId, string contentHash, CancellationToken ct = default, string? cacheOwnerKey = null)
    {
        ValidateScope(tenantId, contentHash);
        return objects.DeletePrefixAsync(StageRoot(tenantId, contentHash, cacheOwnerKey), ct);
    }

    private async Task<T?> ReadJsonAsync<T>(string key, CancellationToken ct)
    {
        await using var read = await objects.OpenReadAsync(key, ct: ct);
        if (read is null) return default;
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(read.Stream, JsonOpts, ct);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private async Task PutJsonAsync<T>(string key, T value, CancellationToken ct)
    {
        await using var buffer = new MemoryStream();
        await JsonSerializer.SerializeAsync(buffer, value, JsonOpts, ct);
        buffer.Position = 0;
        var hash = HashHex(buffer.ToArray());
        buffer.Position = 0;
        await objects.PutAsync(key, buffer, "application/json", hash, ct);
    }

    private async Task PutBytesAsync(string key, byte[] bytes, string contentType, string sha256, CancellationToken ct)
    {
        await using var stream = new MemoryStream(bytes, writable: false);
        await objects.PutAsync(key, stream, contentType, sha256, ct);
    }

    private static string StageRoot(Guid tenantId, string contentHash, string? cacheOwnerKey = null)
        => DocumentObjectKeys.PdfStages(tenantId, contentHash, cacheOwnerKey ?? OcrIngestionScope.CurrentCacheOwnerKey);

    private static string Stage1PngKey(Guid tenantId, string contentHash, int scalePx, int page)
        => StageRoot(tenantId, contentHash) + FormattableString.Invariant($"render/{scalePx}/page-{page}.png");

    private static string Stage1MetaKey(Guid tenantId, string contentHash, int scalePx, int page)
        => StageRoot(tenantId, contentHash) + FormattableString.Invariant($"render/{scalePx}/page-{page}.meta.json");

    private static string Stage2PreviewKey(Guid tenantId, string contentHash, string configHash, int page)
        => StageRoot(tenantId, contentHash) + FormattableString.Invariant($"layout/{configHash}/page-{page}/preview.png");

    private static string Stage2CropKey(Guid tenantId, string contentHash, string configHash, int page, string assetName)
        => StageRoot(tenantId, contentHash) + FormattableString.Invariant($"layout/{configHash}/page-{page}/{assetName}");

    private static string Stage2MetaKey(Guid tenantId, string contentHash, string configHash, int page)
        => StageRoot(tenantId, contentHash) + FormattableString.Invariant($"layout/{configHash}/page-{page}.layout.json");

    private static string Stage3PageKey(Guid tenantId, string contentHash, string configHash, int page)
        => StageRoot(tenantId, contentHash) + FormattableString.Invariant($"ocr/{configHash}/page-{page}.ocr.json");

    private static string Stage3ManifestKey(Guid tenantId, string contentHash, string configHash)
        => StageRoot(tenantId, contentHash) + FormattableString.Invariant($"ocr/{configHash}/segments.json");

    private static string Stage3LatestKey(Guid tenantId, string contentHash)
        => StageRoot(tenantId, contentHash) + "ocr/latest.json";

    private static string Stage4Key(Guid tenantId, string contentHash, string configHash)
        => StageRoot(tenantId, contentHash) + FormattableString.Invariant($"embed/{configHash}/chunks.json");

    private static void ValidateScope(Guid tenantId, string contentHash)
    {
        if (tenantId == Guid.Empty) throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        ValidateHashSegment(contentHash, nameof(contentHash));
    }

    private static void ValidateHashSegment(string hash, string paramName)
    {
        if (string.IsNullOrWhiteSpace(hash) || hash.Length > 128 || hash.Any(c => !char.IsAsciiHexDigitLower(c) && !char.IsAsciiDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Stage hash key contains invalid characters.", paramName);
    }

    private static string HashHex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed record LatestStagePointer(string ConfigHash, string Stage2ConfigHash, int TotalPages, DateTimeOffset CompletedAtUtc);
}
