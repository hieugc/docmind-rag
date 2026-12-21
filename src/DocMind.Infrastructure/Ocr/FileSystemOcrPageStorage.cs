using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Ocr;

public sealed class FileSystemOcrPageStorage(IOptions<OcrStorageOptions> options) : IOcrPageStorage
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private string RootPath => options.Value.PageStorePath;

    public async Task SavePageImagesAsync(
        Guid documentId,
        int pageNumber,
        IReadOnlyList<OcrPageImageData> images,
        CancellationToken ct = default)
    {
        if (documentId == Guid.Empty || images.Count == 0) return;

        var pageDir = GetPageDirectory(documentId, pageNumber);
        Directory.CreateDirectory(pageDir);

        var manifest = new List<ManifestEntry>(images.Count);
        for (var i = 0; i < images.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var img = images[i];
            var ext = MimeToExtension(img.MimeType);
            var fileName = $"img_{i:D3}{ext}";
            var fullPath = Path.Combine(pageDir, fileName);
            await File.WriteAllBytesAsync(fullPath, img.Bytes, ct);
            manifest.Add(new ManifestEntry(fileName, img.MimeType, img.SourceMeta));
        }

        var manifestPath = Path.Combine(pageDir, "manifest.json");
        var json = JsonSerializer.Serialize(manifest, JsonOpts);
        await File.WriteAllTextAsync(manifestPath, json, ct);
    }

    public async Task<IReadOnlyList<OcrPageImageData>> GetPageImagesAsync(
        Guid documentId,
        int pageNumber,
        CancellationToken ct = default)
    {
        var pageDir = GetPageDirectory(documentId, pageNumber);
        var manifestPath = Path.Combine(pageDir, "manifest.json");
        if (!File.Exists(manifestPath)) return [];

        var json = await File.ReadAllTextAsync(manifestPath, ct);
        var manifest = JsonSerializer.Deserialize<List<ManifestEntry>>(json, JsonOpts);
        if (manifest is null || manifest.Count == 0) return [];

        var result = new List<OcrPageImageData>(manifest.Count);
        foreach (var entry in manifest)
        {
            ct.ThrowIfCancellationRequested();
            var fullPath = Path.Combine(pageDir, entry.FileName);
            if (!File.Exists(fullPath)) continue;
            var bytes = await File.ReadAllBytesAsync(fullPath, ct);
            result.Add(new OcrPageImageData(bytes, entry.MimeType, entry.SourceMeta));
        }

        return result;
    }

    public Task<IReadOnlyList<int>> ListStoredPageNumbersAsync(Guid documentId, CancellationToken ct = default)
    {
        var docDir = GetDocumentDirectory(documentId);
        if (!Directory.Exists(docDir))
            return Task.FromResult<IReadOnlyList<int>>([]);

        var pages = Directory.GetDirectories(docDir, "page-*")
            .Select(Path.GetFileName)
            .Select(name => name is not null && int.TryParse(name.AsSpan("page-".Length), out var n) ? n : (int?)null)
            .Where(n => n.HasValue)
            .Select(n => n!.Value)
            .OrderBy(n => n)
            .ToList();

        return Task.FromResult<IReadOnlyList<int>>(pages);
    }

    public Task DeleteDocumentPagesAsync(Guid documentId, CancellationToken ct = default)
    {
        var docDir = GetDocumentDirectory(documentId);
        try
        {
            if (Directory.Exists(docDir))
                Directory.Delete(docDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
        return Task.CompletedTask;
    }

    private string GetDocumentDirectory(Guid documentId)
        => Path.Combine(RootPath, documentId.ToString("N"));

    private string GetPageDirectory(Guid documentId, int pageNumber)
        => Path.Combine(GetDocumentDirectory(documentId), $"page-{pageNumber}");

    private static string MimeToExtension(string mimeType) => mimeType.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => ".jpg",
        "image/webp" => ".webp",
        _ => ".png"
    };

    private sealed record ManifestEntry(string FileName, string MimeType, DocumentSourceMeta? SourceMeta = null);
}
