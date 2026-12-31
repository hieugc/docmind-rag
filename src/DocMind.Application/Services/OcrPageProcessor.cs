using DocMind.Application.Abstractions;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public static class OcrPageProcessor
{
    public const int MaxImages = 16;
    public const int MaxImageBytes = 20 * 1024 * 1024;

    public static ParsedSegment? ToSegment(OcrResult result, OcrPageImageData image, int pageNumber, double needsReviewThreshold = 0.75)
    {
        result = OcrQualityValidator.Assess(result, image.SourceMeta?.RegionType, needsReviewThreshold);
        var text = TextNormalizer.Normalize(OcrQualityValidator.IndexText(result));
        if (string.IsNullOrWhiteSpace(text) || !text.Any(char.IsLetterOrDigit)) return null;
        if (image.SourceMeta?.ExtractionMethod == DocumentTextPostProcessor.LayoutOcr)
            text = DocumentTextPostProcessor.RepairProse(text);
        var title = image.SourceMeta?.FigureIndex is int figure
            ? $"Page {pageNumber} Figure {figure}"
            : !string.IsNullOrWhiteSpace(image.SourceMeta?.RegionType)
                ? $"Page {pageNumber} — {image.SourceMeta.RegionType}"
                : $"Page {pageNumber} (OCR)";
        return new ParsedSegment(text, pageNumber, title, IsOcr: true, OcrConfidence: result.Confidence,
            NeedsReview: result.ForceNeedsReview, SourceMeta: image.SourceMeta ?? new DocumentSourceMeta(Page: pageNumber));
    }

    public static string PromptTaskFor(string? regionType) => regionType switch
    {
        "table" => "ocr.vision.table",
        "isolate_formula" => "ocr.vision.formula",
        "figure" => "ocr.vision.figure",
        "title" or "plain_text" or "figure_caption" or "table_caption" or "table_footnote" or "formula_caption" => "ocr.vision.text",
        _ => "ocr.vision"
    };

    /// <summary>
    /// Groups page regions by PromptTask before batching by count and byte ceiling,
    /// preserving each item's original XY-Cut OrderIndex for deterministic reassembly.
    /// </summary>
    public static List<List<(int OrderIndex, OcrPageImageData Image)>> BuildTaskGroupedBatches(
        IReadOnlyList<OcrPageImageData> images,
        int maxCount,
        long maxBytes)
    {
        var taskOrder = new List<string>();
        var grouped = new Dictionary<string, List<(int OrderIndex, OcrPageImageData Image)>>(StringComparer.Ordinal);

        for (var i = 0; i < images.Count; i++)
        {
            var img = images[i];
            if (img.Bytes.LongLength > maxBytes)
                throw new InvalidOperationException($"Image region {i + 1} exceeds the {maxBytes / (1024 * 1024)} MB per-batch budget.");

            var task = PromptTaskFor(img.SourceMeta?.RegionType);
            if (!grouped.TryGetValue(task, out var list))
            {
                list = [];
                grouped[task] = list;
                taskOrder.Add(task);
            }
            list.Add((i, img));
        }

        var batches = new List<List<(int OrderIndex, OcrPageImageData Image)>>();
        foreach (var task in taskOrder)
        {
            var group = grouped[task];
            // Dense HTML tables generate far more output tokens and latency than prose regions; cap table batches at 2
            // to prevent 45s timeouts and mid-table HTML truncation on multi-table catalog pages.
            var taskMaxCount = task == "ocr.vision.table" ? Math.Min(maxCount, 2) : maxCount;
            var current = new List<(int OrderIndex, OcrPageImageData Image)>(Math.Min(taskMaxCount, group.Count));
            long currentBytes = 0;
            foreach (var item in group)
            {
                if (current.Count >= taskMaxCount || (current.Count > 0 && currentBytes + item.Image.Bytes.LongLength > maxBytes))
                {
                    batches.Add(current);
                    current = new List<(int OrderIndex, OcrPageImageData Image)>(taskMaxCount);
                    currentBytes = 0;
                }
                current.Add(item);
                currentBytes += item.Image.Bytes.LongLength;
            }
            if (current.Count > 0) batches.Add(current);
        }

        return batches;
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
