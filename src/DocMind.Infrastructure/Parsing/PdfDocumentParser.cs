using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Ocr;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DocMind.Infrastructure.Parsing;

public sealed class PdfDocumentParser(
    IOcrService ocrService,
    IOcrPageStorage? pageStorage = null,
    IOptions<IngestionOptions>? options = null,
    LayoutSidecarPdfExtractor? layoutSidecar = null,
    FullPageVisionPdfExtractor? fullPageVision = null) : IDocumentParser, ILayoutPdfExtractor
{
    private const long MaxImagePixels = 16_000_000;
    private IngestionOptions Limits { get; } = options?.Value ?? new IngestionOptions();

    public bool CanParse(string fileName, string contentType)
        => Path.GetExtension(fileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
           || contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);

    public Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
        => Limits.PdfLayoutMode switch
        {
            PdfLayoutMode.HybridPdfPig => ExtractAsync(content, fileName, ct),
            PdfLayoutMode.LayoutSidecar => (layoutSidecar ?? throw new InvalidOperationException("PDF layout sidecar is unavailable."))
                .ExtractAsync(content, fileName, ct),
            PdfLayoutMode.FullPageVision => (fullPageVision ?? throw new InvalidOperationException("Full-page PDF Vision is unavailable."))
                .ExtractAsync(content, fileName, ct),
            _ => throw new InvalidOperationException("Ingestion:PdfLayoutMode is invalid.")
        };

    public async Task<IReadOnlyList<ParsedSegment>> ExtractAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        if (Limits.MinImageDimensionPx < 1 || Limits.MinImageBytes < 1)
            throw new InvalidOperationException("PDF image thresholds must be positive.");

        var segments = new List<ParsedSegment>();
        using var pdf = PdfDocument.Open(content);

        foreach (var page in pdf.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            var rawText = TextNormalizer.Normalize(ContentOrderTextExtractor.GetText(page));
            var images = new List<OcrPageImageData>();
            long totalBytes = 0;

            foreach (var image in page.GetImages())
            {
                ct.ThrowIfCancellationRequested();
                if (image.IsImageMask || image.WidthInSamples < Limits.MinImageDimensionPx
                    || image.HeightInSamples < Limits.MinImageDimensionPx
                    || (long)image.WidthInSamples * image.HeightInSamples > MaxImagePixels)
                {
                    continue;
                }

                var mimeType = "image/png";
                if (!image.TryGetPng(out var bytes))
                {
                    var raw = image.RawMemory;
                    if (raw.Length < 3 || !raw.Span[..3].SequenceEqual(new byte[] { 0xff, 0xd8, 0xff })) continue;
                    bytes = raw.ToArray();
                    mimeType = "image/jpeg";
                }

                if (bytes.Length < Limits.MinImageBytes) continue;
                totalBytes += bytes.Length;
                if (images.Count >= OcrPageProcessor.MaxImages || totalBytes > OcrPageProcessor.MaxImageBytes)
                    throw new InvalidDataException("PDF figures exceed the OCR page image budget.");

                var box = image.BoundingBox;
                var corners = new[] { box.BottomLeft, box.BottomRight, box.TopLeft, box.TopRight };
                images.Add(new OcrPageImageData(bytes, mimeType,
                    new DocumentSourceMeta(Page: page.Number,
                        Bbox: [corners.Min(c => c.X), corners.Min(c => c.Y), corners.Max(c => c.X), corners.Max(c => c.Y)],
                        FigureIndex: images.Count + 1,
                        FigureUrl: pageStorage is not null && OcrIngestionScope.CurrentDocumentId is Guid documentId
                            ? OcrIngestionScope.CurrentAssetAttemptId.HasValue
                                ? $"/api/documents/{documentId:D}/assets/{ObjectOcrPageStorage.AssetName(page.Number, images.Count, mimeType)}"
                                : $"/api/documents/{documentId:D}/pages/{page.Number}/images/{images.Count + 1}"
                            : null)));
            }

            var results = await OcrPageProcessor.ExtractAsync(ocrService, images, page.Number, $"{fileName} Page {page.Number}", ct);
            var figures = results.Select((result, i) => OcrPageProcessor.ToSegment(result, images[i], page.Number))
                .OfType<ParsedSegment>().ToArray();

            if (!string.IsNullOrWhiteSpace(rawText))
            {
                segments.Add(new ParsedSegment(rawText, page.Number, $"Page {page.Number}",
                    OcrConfidence: 1.0, SourceMeta: new DocumentSourceMeta(Page: page.Number)));
            }

            segments.AddRange(figures);
            if (images.Count > 0 && pageStorage is not null && OcrIngestionScope.CurrentDocumentId is Guid doc)
                await pageStorage.SavePageImagesAsync(doc, page.Number, images, ct);
        }

        return segments;
    }
}
