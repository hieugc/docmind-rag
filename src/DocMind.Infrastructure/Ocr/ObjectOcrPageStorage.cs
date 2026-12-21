using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.Infrastructure.Ocr;

public sealed partial class ObjectOcrPageStorage(
    IObjectStorage objects, IServiceScopeFactory scopes, FileSystemOcrPageStorage legacy) : IOcrPageStorage
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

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
            manifest.Add(new ImageLocation(name, mime, image.SourceMeta));
        }
        using var serialized = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(manifest, Json), writable: false);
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
        return await scope.ServiceProvider.GetRequiredService<IDocumentStore>().GetAsync(documentId, ct);
    }

    private async Task<ImageLocation[]> GetManifestAsync(string prefix, CancellationToken ct)
    {
        await using var file = await objects.OpenReadAsync(prefix + "manifest.json", ct: ct);
        if (file is null || file.Length > 64 * 1024) return [];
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
