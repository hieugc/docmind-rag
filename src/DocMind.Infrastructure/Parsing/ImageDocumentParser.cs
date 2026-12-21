using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.Infrastructure.Parsing;

public sealed class ImageDocumentParser(
    IOcrService ocrService,
    IOcrPageStorage? pageStorage = null) : IDocumentParser
{
    private const double ReviewThreshold = 0.75;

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
        if (pageStorage is not null && OcrIngestionScope.CurrentDocumentId is Guid activeDocId)
        {
            await pageStorage.SavePageImagesAsync(activeDocId, 1, [new OcrPageImageData(bytes, mime)], ct);
        }

        var ocr = await ocrService.ExtractMarkdownAsync(bytes, mime, fileName, ct);

        if (string.IsNullOrWhiteSpace(ocr.MarkdownText)) return [];

        return
        [
            new ParsedSegment(
                TextNormalizer.Normalize(ocr.MarkdownText),
                PageNumber: 1,
                SectionTitle: "OCR Extracted Image",
                IsOcr: true,
                OcrConfidence: ocr.Confidence,
                NeedsReview: ocr.Confidence < ReviewThreshold)
        ];
    }
}
