using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Ocr;

public sealed partial class ObjectOcrPageStorage(
    IObjectStorage objects,
    IServiceScopeFactory scopes,
    FileSystemOcrPageStorage legacy,
    IOptions<IngestionOptions>? ingestionOptions = null,
    ISystemSettingsProvider? settingsProvider = null,
    IHttpContextAccessor? httpContextAccessor = null) : IOcrPageStorage, IOcrPageDiagnosticsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private async ValueTask<long> GetMaxDiagnosticsBytesAsync(CancellationToken ct)
    {
        var raw = settingsProvider is not null
            ? (await settingsProvider.GetCurrentAsync(ct)).MaxDiagnosticsBytes
            : ingestionOptions?.Value.MaxDiagnosticsBytes ?? 4L * 1024 * 1024;
        return Math.Clamp(raw, 262_144L, 33_554_432L);
    }

    internal async Task SavePreviewAsync(int page, byte[] png, CancellationToken ct)
    {
        if (OcrIngestionScope.CurrentDocumentId is not Guid doc || OcrIngestionScope.CurrentTenantId is not Guid tenant
            || OcrIngestionScope.CurrentAssetAttemptId is not Guid attempt) return;
        OcrIngestionScope.Checkpoints?.TrackAsset(page, "preview.png", "image/png", png);
        using var stream = new MemoryStream(png, writable: false);
        await objects.PutAsync(PagePrefix(tenant, doc, attempt, page) + "preview.png", stream, "image/png", ct: ct);
    }

    public async Task SavePageImagesAsync(Guid documentId, int pageNumber, IReadOnlyList<OcrPageImageData> images, CancellationToken ct = default)
    {
        if (OcrIngestionScope.CurrentDocumentId != documentId || OcrIngestionScope.CurrentTenantId is not Guid tenant
            || OcrIngestionScope.CurrentAssetAttemptId is not Guid attempt || images.Count == 0)
        {
            return;
        }

        var prefix = PagePrefix(tenant, documentId, attempt, pageNumber);
        var manifest = new List<ImageLocation>(images.Count);
        for (var index = 0; index < images.Count; index++)
        {
            var image = images[index];
            var mime = image.MimeType is "image/jpeg" or "image/webp" ? image.MimeType : "image/png";
            var name = AssetName(pageNumber, index, mime);
            using var bytes = new MemoryStream(image.Bytes, writable: false);
            await objects.PutAsync(prefix + name, bytes, mime, ct: ct);
            OcrIngestionScope.Checkpoints?.TrackAsset(pageNumber, name, mime, image.Bytes);
            manifest.Add(new ImageLocation(name, mime, image.SourceMeta));
        }
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
        OcrIngestionScope.Checkpoints?.TrackAsset(pageNumber, "manifest.json", "application/json", json);
        using var serialized = new MemoryStream(json, writable: false);
        await objects.PutAsync(prefix + "manifest.json", serialized, "application/json", ct: ct);
    }

    public async Task<IReadOnlyList<OcrPageImageData>> GetPageImagesAsync(Guid documentId, int pageNumber, CancellationToken ct = default)
    {
        var doc = await FindDocumentAsync(documentId, ct);
        if (doc is null) return [];
        if (doc.AssetAttemptId is not Guid attempt) return await legacy.GetPageImagesAsync(documentId, pageNumber, ct);

        var prefix = PagePrefix(doc.TenantId, documentId, attempt, pageNumber);
        var page = await GetManifestAsync(prefix, ct);
        var result = new List<OcrPageImageData>(page.Length);
        foreach (var asset in page)
        {
            if (!IsAssetForPage(asset.Name, pageNumber)) continue;
            await using var file = await objects.OpenReadAsync(prefix + asset.Name, ct: ct);
            if (file is null || file.Length > OcrPageProcessor.MaxImageBytes) continue;
            using var buffer = new MemoryStream((int)file.Length);
            await file.Stream.CopyToAsync(buffer, ct);
            result.Add(new OcrPageImageData(buffer.ToArray(), asset.MimeType, asset.SourceMeta));
        }
        return result;
    }

    public async Task<IReadOnlyList<int>> ListStoredPageNumbersAsync(Guid documentId, CancellationToken ct = default)
    {
        var doc = await FindDocumentAsync(documentId, ct);
        if (doc is null) return [];
        if (doc.AssetAttemptId is not Guid attempt) return await legacy.ListStoredPageNumbersAsync(documentId, ct);
        var prefix = DocumentObjectKeys.Figures(doc.TenantId, doc.Id, attempt);
        var keys = await objects.ListKeysAsync(prefix, ct);
        return keys.Where(key => key.EndsWith("/manifest.json", StringComparison.Ordinal))
            .Select(key => Path.GetFileName(Path.GetDirectoryName(key)))
            .Where(name => name?.StartsWith("page-", StringComparison.Ordinal) == true)
            .Select(name => int.TryParse(name!.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var page) ? page : 0)
            .Where(page => page > 0).Distinct().Order().ToArray();
    }

    public Task DeleteDocumentPagesAsync(Guid documentId, CancellationToken ct = default)
        => legacy.DeleteDocumentPagesAsync(documentId, ct);

    public async Task SavePageDiagnosticsAsync(
        Guid tenantId,
        Guid documentId,
        OcrPageDiagnostics diagnostics,
        byte[]? previewPng,
        CancellationToken ct = default)
    {
        var prefix = DocumentObjectKeys.DiagnosticPage(tenantId, documentId, diagnostics.PageNumber);
        if (previewPng is { Length: > 0 } && previewPng.Length <= OcrPageProcessor.MaxImageBytes)
        {
            using var previewStream = new MemoryStream(previewPng, writable: false);
            await objects.PutAsync(prefix + "preview.png", previewStream, "image/png", ct: ct);
        }

        var maxBytes = await GetMaxDiagnosticsBytesAsync(ct);
        var json = JsonSerializer.SerializeToUtf8Bytes(diagnostics, Json);
        if (json.Length > maxBytes)
            throw new InvalidDataException("OCR diagnostic payload exceeds size limit.");
        using var jsonStream = new MemoryStream(json, writable: false);
        await objects.PutAsync(prefix + "layout-debug.json", jsonStream, "application/json", ct: ct);
    }

    public async Task<OcrPageDiagnostics?> GetPageDiagnosticsAsync(
        Guid tenantId,
        Guid documentId,
        int pageNumber,
        CancellationToken ct = default)
    {
        if (pageNumber < 1) return null;
        var maxBytes = await GetMaxDiagnosticsBytesAsync(ct);
        var key = DocumentObjectKeys.DiagnosticPage(tenantId, documentId, pageNumber) + "layout-debug.json";
        await using var file = await objects.OpenReadAsync(key, ct: ct);
        if (file is null || file.Length <= 0 || file.Length > maxBytes) return null;
        return await JsonSerializer.DeserializeAsync<OcrPageDiagnostics>(file.Stream, Json, ct);
    }

    public async Task<(ObjectRead Read, string Mime)?> OpenPreviewAsync(
        Guid tenantId,
        Guid documentId,
        Guid? assetAttemptId,
        int pageNumber,
        CancellationToken ct = default)
    {
        if (pageNumber < 1) return null;
        var diagKey = DocumentObjectKeys.DiagnosticPage(tenantId, documentId, pageNumber) + "preview.png";
        var diagRead = await objects.OpenReadAsync(diagKey, ct: ct);
        if (diagRead is not null)
            return (diagRead, "image/png");

        if (assetAttemptId is Guid attempt)
        {
            var figureKey = PagePrefix(tenantId, documentId, attempt, pageNumber) + "preview.png";
            var figureRead = await objects.OpenReadAsync(figureKey, ct: ct);
            if (figureRead is not null)
                return (figureRead, "image/png");
        }

        return null;
    }

    public async Task<IReadOnlyList<int>> ListDiagnosticPagesAsync(
        Guid tenantId,
        Guid documentId,
        CancellationToken ct = default)
    {
        var prefix = DocumentObjectKeys.Diagnostics(tenantId, documentId);
        var keys = await objects.ListKeysAsync(prefix, ct);
        return ExtractPageNumbers(keys, "/layout-debug.json");
    }

    public async Task<IReadOnlyList<int>> ListStoredOcrPagesAsync(
        Guid tenantId,
        Guid documentId,
        Guid? assetAttemptId,
        CancellationToken ct = default)
    {
        if (assetAttemptId is not Guid attempt) return [];
        var prefix = DocumentObjectKeys.Figures(tenantId, documentId, attempt);
        var keys = await objects.ListKeysAsync(prefix, ct);
        return ExtractPageNumbers(keys, "/manifest.json");
    }

    private static int[] ExtractPageNumbers(IReadOnlyList<string> keys, string suffix)
        => keys.Where(key => key.EndsWith(suffix, StringComparison.Ordinal))
            .Select(key => Path.GetFileName(Path.GetDirectoryName(key)))
            .Where(name => name?.StartsWith("page-", StringComparison.Ordinal) == true)
            .Select(name => int.TryParse(name!.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var page) ? page : 0)
            .Where(page => page > 0)
            .Distinct()
            .Order()
            .ToArray();

    public async Task<(ObjectRead Read, string Mime)?> OpenPublishedAssetAsync(
        KnowledgeDocument doc, string assetName, CancellationToken ct)
    {
        var name = SafeName().Match(assetName);
        if (!name.Success || !int.TryParse(name.Groups["page"].Value, CultureInfo.InvariantCulture, out var page))
            return null;

        if (doc.AssetAttemptId is not Guid attempt)
        {
            var images = await legacy.GetPageImagesAsync(doc.Id, page, ct);
            for (var index = 0; index < images.Count; index++)
            {
                var image = images[index];
                if (AssetName(page, index, image.MimeType) == assetName)
                    return (new ObjectRead(new MemoryStream(image.Bytes, writable: false), image.Bytes.Length), image.MimeType);
            }
            return null;
        }

        var prefix = PagePrefix(doc.TenantId, doc.Id, attempt, page);
        var saved = (await GetManifestAsync(prefix, ct)).FirstOrDefault(item => item.Name == assetName);
        if (saved is null) return null;
        var read = await objects.OpenReadAsync(prefix + saved.Name, ct: ct);
        return read is null ? null : (read, saved.MimeType);
    }

    private async Task<KnowledgeDocument?> FindDocumentAsync(Guid documentId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        if (OcrIngestionScope.CurrentTenantId is Guid scopeTenant && scopeTenant != Guid.Empty)
        {
            var db = sp.GetService<DocMindDbContext>();
            if (db is not null)
            {
                return await db.Documents.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(d => d.Id == documentId && d.TenantId == scopeTenant && d.DeletedFromWorkspaceAtUtc == null, ct);
            }
            sp.GetRequiredService<MutableTenantContext>()
                .Set(scopeTenant, OcrIngestionScope.CurrentAccountId, "System", true);
        }
        else if (httpContextAccessor?.HttpContext?.RequestServices.GetService<ITenantContext>() is { } reqTenant)
        {
            sp.GetRequiredService<MutableTenantContext>().Set(
                reqTenant.TenantId, reqTenant.AccountId, reqTenant.Role, reqTenant.IsAuthenticated,
                reqTenant.GetOwnerUserId(), reqTenant.GetScopeMode());
        }
        return await sp.GetRequiredService<IDocumentStore>().GetMetadataAsync(documentId, ct);
    }

    private async Task<ImageLocation[]> GetManifestAsync(string prefix, CancellationToken ct)
    {
        await using var file = await objects.OpenReadAsync(prefix + "manifest.json", ct: ct);
        if (file is null || file.Length > 2 * 1024 * 1024) return [];
        return await JsonSerializer.DeserializeAsync<ImageLocation[]>(file.Stream, Json, ct) ?? [];
    }

    private static string PagePrefix(Guid tenant, Guid doc, Guid attempt, int page)
        => DocumentObjectKeys.Figures(tenant, doc, attempt) + "page-" + page.ToString(CultureInfo.InvariantCulture) + "/";

    private static bool IsAssetForPage(string name, int page)
        => SafeName().IsMatch(name) && name.StartsWith($"page-{page}-", StringComparison.Ordinal);

    public static string AssetName(int page, int index, string mime) => FormattableString.Invariant(
        $"page-{page}-img-{index:D3}.{(mime is "image/jpeg" or "image/jpg" ? "jpg" : mime == "image/webp" ? "webp" : "png")}");

    [GeneratedRegex(@"\Apage-(?<page>[1-9][0-9]{0,8})-img-[0-9]{3}\.(png|jpg|webp)\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeName();

    private sealed record ImageLocation(string Name, string MimeType, DocumentSourceMeta? SourceMeta);
}
