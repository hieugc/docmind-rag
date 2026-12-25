using DocMind.Application.Abstractions;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public static class OcrPageProcessor
{
    public const int MaxImages = 16;
    public const int MaxImageBytes = 20 * 1024 * 1024;

    public static ParsedSegment? ToSegment(OcrResult result, OcrPageImageData image, int pageNumber, double needsReviewThreshold = 0.75)
    {
        var text = TextNormalizer.Normalize(result.MarkdownText);
        if (string.IsNullOrWhiteSpace(text) || !text.Any(char.IsLetterOrDigit)) return null;
        if (image.SourceMeta?.ExtractionMethod == DocumentTextPostProcessor.LayoutOcr)
            text = DocumentTextPostProcessor.RepairProse(text);
        var title = image.SourceMeta?.FigureIndex is int figure
            ? $"Page {pageNumber} Figure {figure}"
            : !string.IsNullOrWhiteSpace(image.SourceMeta?.RegionType)
                ? $"Page {pageNumber} — {image.SourceMeta.RegionType}"
                : $"Page {pageNumber} (OCR)";
        return new ParsedSegment(text, pageNumber, title, IsOcr: true, OcrConfidence: result.Confidence,
            NeedsReview: result.Confidence < needsReviewThreshold, SourceMeta: image.SourceMeta ?? new DocumentSourceMeta(Page: pageNumber));
    }

    public static async Task<IReadOnlyList<OcrResult>> ExtractAsync(
        IOcrService ocr, IReadOnlyList<OcrPageImageData> images, int pageNumber,
        string contextHint, CancellationToken ct, bool bypassCache = false)
    {
        if (images.Count == 0) return [];
        if (images.Count > MaxImages || images.Sum(image => (long)image.Bytes.Length) > MaxImageBytes)
            throw new InvalidDataException("OCR image batch exceeds the page image budget.");

        using var pageScope = OcrIngestionScope.BeginPage(pageNumber);
        if (ocr is IPageOcrService batch)
            return await batch.ExtractPageAsync(images, contextHint, bypassCache, ct);

        var results = new List<OcrResult>(images.Count);
        foreach (var image in images)
        {
            results.Add(ocr is ICacheableOcrService cacheable
                ? await cacheable.ExtractMarkdownAsync(image.Bytes, image.MimeType, contextHint, bypassCache, ct)
                : await ocr.ExtractMarkdownAsync(image.Bytes, image.MimeType, contextHint, ct));
        }
        return results;
    }
}
