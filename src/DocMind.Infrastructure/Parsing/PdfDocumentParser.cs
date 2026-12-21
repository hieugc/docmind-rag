using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using UglyToad.PdfPig;

namespace DocMind.Infrastructure.Parsing;

public sealed class PdfDocumentParser(
    IOcrService ocrService,
    IOcrPageStorage? pageStorage = null) : IDocumentParser
{
    private const int MinTextLayerChars = 40;
    private const double ReviewThreshold = 0.75;

    public bool CanParse(string fileName, string contentType)
    {
        return Path.GetExtension(fileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            || contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(
        Stream content,
        string fileName,
        CancellationToken ct = default)
    {
        var segments = new List<ParsedSegment>();
        using var pdf = PdfDocument.Open(content);

        foreach (var page in pdf.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            var rawText = TextNormalizer.Normalize(page.Text);
            var nonWsCount = rawText.Count(c => !char.IsWhiteSpace(c));

            if (nonWsCount >= MinTextLayerChars)
            {
                segments.Add(new ParsedSegment(
                    rawText,
                    PageNumber: page.Number,
                    SectionTitle: $"Page {page.Number}",
                    IsOcr: false,
                    OcrConfidence: 1.0,
                    NeedsReview: false));
                continue;
            }

            // Scanned or image-heavy page: extract embedded images and run Vision OCR
            var pageBuilder = new StringBuilder();
            var minConfidence = 1.0;
            var hadOcr = false;
            var storedImages = new List<OcrPageImageData>();

            foreach (var img in page.GetImages())
            {
                ct.ThrowIfCancellationRequested();
                byte[]? imgBytes = null;
                var mime = "image/png";

                if (img.TryGetPng(out var pngBytes))
                {
                    imgBytes = pngBytes;
                }
                else if (img.RawBytes.Length > 0)
                {
                    imgBytes = img.RawBytes.ToArray();
                    mime = "image/jpeg";
                }

                if (imgBytes is null || imgBytes.Length == 0) continue;

                storedImages.Add(new OcrPageImageData(imgBytes, mime));

                var ocr = await ocrService.ExtractMarkdownAsync(
                    imgBytes, mime, $"{fileName} Page {page.Number}", ct);
                if (!string.IsNullOrWhiteSpace(ocr.MarkdownText))
                {
                    pageBuilder.AppendLine(ocr.MarkdownText);
                    pageBuilder.AppendLine();
                    minConfidence = Math.Min(minConfidence, ocr.Confidence);
                    hadOcr = true;
                }
            }

            if (pageStorage is not null && OcrIngestionScope.CurrentDocumentId is Guid activeDocId && storedImages.Count > 0)
            {
                await pageStorage.SavePageImagesAsync(activeDocId, page.Number, storedImages, ct);
            }

            var combined = TextNormalizer.Normalize(pageBuilder.ToString());
            if (!string.IsNullOrWhiteSpace(combined))
            {
                segments.Add(new ParsedSegment(
                    combined,
                    PageNumber: page.Number,
                    SectionTitle: $"Page {page.Number} (OCR)",
                    IsOcr: hadOcr,
                    OcrConfidence: minConfidence,
                    NeedsReview: minConfidence < ReviewThreshold));
            }
            else if (!string.IsNullOrWhiteSpace(rawText))
            {
                segments.Add(new ParsedSegment(
                    rawText,
                    PageNumber: page.Number,
                    SectionTitle: $"Page {page.Number}",
                    IsOcr: false,
                    OcrConfidence: 1.0,
                    NeedsReview: false));
            }
        }

        return segments;
    }
}
