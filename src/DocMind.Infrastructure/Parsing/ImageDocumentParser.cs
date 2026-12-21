using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.Infrastructure.Parsing;

public sealed class ImageDocumentParser(
    IOcrService ocrService,
    IOcrPageStorage? pageStorage = null) : IDocumentParser
{
    private static readonly Dictionary<string, string> ExtensionMimeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp"
    };

    public bool CanParse(string fileName, string contentType)
    {
        var ext = Path.GetExtension(fileName);
        return ExtensionMimeMap.ContainsKey(ext)
            || contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(
        Stream content,
        string fileName,
        CancellationToken ct = default)
    {
        await using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        if (bytes.Length == 0) return [];

        var ext = Path.GetExtension(fileName);
        var mime = ExtensionMimeMap.GetValueOrDefault(ext, "image/png");
        var image = new OcrPageImageData(bytes, mime);
        var results = await OcrPageProcessor.ExtractAsync(ocrService, [image], 1, fileName, ct);
        if (pageStorage is not null && OcrIngestionScope.CurrentDocumentId is Guid activeDocId)
            await pageStorage.SavePageImagesAsync(activeDocId, 1, [image], ct);

        var segment = OcrPageProcessor.ToSegment(results[0], image, 1);
        return segment is null ? [] : [segment with { SectionTitle = "OCR Extracted Image" }];
    }
}
