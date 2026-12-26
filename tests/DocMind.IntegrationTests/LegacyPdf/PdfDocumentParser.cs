using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Ocr;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DocMind.Infrastructure.Parsing;

public sealed partial class PdfDocumentParser(
    IOcrService ocrService,
    IOcrPageStorage? pageStorage = null,
    IOptions<IngestionOptions>? options = null,
    LayoutSidecarPdfExtractor? layoutSidecar = null,
    FullPageVisionPdfExtractor? fullPageVision = null,
    IOptions<AiOptions>? ai = null) : IDocumentParser
{
    private const long MaxImagePixels = 16_000_000;
    private IngestionOptions Limits { get; } = options?.Value ?? new IngestionOptions();

    public bool CanParse(string fileName, string contentType)
        => Path.GetExtension(fileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
           || contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);

    public Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
        => ExtractAdaptiveLayoutAsync(content, fileName, ct);

    private async Task<PdfCheckpoints?> StartPagesAsync(int total, CancellationToken ct)
    {
        var pages = OcrIngestionScope.Checkpoints;
        if (pages is null) return null;
        PromptVersion? policy = null;
        if (ocrService is AI.VisionLlmOcrService && OcrIngestionScope.Prompts is { } prompts)
        {
            try { policy = await prompts.PinAsync("ocr.vision", ct); }
            catch (PromptUnavailableException) { /* Native pages remain usable. Vision enforces its own pin. */ }
        }
        await pages.StartAsync(total, new
        {
            Pipeline = "adaptive-layout-v1", Limits.PdfLayoutRegions, Limits.PdfLayoutSidecarUrl,
            Limits.ScanCoverageThreshold, Limits.MinCleanNativeCharsPerPage, Limits.MaxNativeTextNoiseRatio,
            Limits.MinImageDimensionPx, Limits.MinImageBytes, Limits.MaxOcrPagesPerFile,
            Service = ocrService.GetType().FullName, ai?.Value.Provider, ai?.Value.ChatModel, ai?.Value.BaseUrl,
            policy?.Version, policy?.Hash
        }, ct);
        return pages;
    }

    private async Task<IReadOnlyList<ParsedSegment>> ExtractAdaptiveLayoutAsync(Stream content, string fileName, CancellationToken ct)
    {
        ValidateImageThresholds();
        PdfPageClassifier.ValidateThresholds(Limits.ScanCoverageThreshold,
            Limits.MinCleanNativeCharsPerPage, Limits.MaxNativeTextNoiseRatio);

        var work = Directory.CreateTempSubdirectory("docmind-adaptive-pdf-");
        try
        {
            var sourcePath = Path.Combine(work.FullName, "input.pdf");
            await using (var spool = File.Create(sourcePath))
                await content.CopyToAsync(spool, ct);

            using var pdf = PdfDocument.Open(sourcePath);
            var checkpoints = await StartPagesAsync(pdf.NumberOfPages, ct);
            var parallelism = Limits.OcrParallelism;
            var results = new List<ParsedSegment>();
            var margins = new Dictionary<int, (double Bottom, double Top)>();

            // Only the serial phase touches PdfPig. Drain each window before decoding more images.
            for (var first = 1; first <= pdf.NumberOfPages; first += parallelism)
            {
                var count = Math.Min(parallelism, pdf.NumberOfPages - first + 1);
                var plans = new PagePlan[count];
                var window = new IReadOnlyList<ParsedSegment>[count];
                for (var i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var page = pdf.GetPage(first + i);
                    var marginBounds = page.CropBox.Bounds;
                    margins.Add(page.Number, page.Rotation.Value == 0 ? (marginBounds.Bottom, marginBounds.Top) : (0, 0));
                    if (checkpoints is not null &&
                        await checkpoints.RestoreAsync(page.Number, Limits.MaxOcrPagesPerFile, ct) is { } saved)
                    {
                        window[i] = saved;
                        continue;
                    }
                    var local = PlanPage(page, ct);
                    if (Limits.PdfLayoutRegions &&
                        (local.Route == PdfPageRoute.FullPageVisionOcr || local.Native.Any(s => s.NeedsReview)))
                    {
                        var bounds = page.CropBox.Bounds;
                        local = local with { Region = new(page.Width, page.Height, page.Rotation.Value,
                            new(bounds.Left, bounds.Bottom, bounds.Right, bounds.Top)) };
                    }
                    plans[i] = local;
                }

                await Parallel.ForEachAsync(Enumerable.Range(0, count),
                    new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
                    async (i, token) =>
                    {
                        if (window[i] is not null) return;
                        var plan = plans[i];
                        if (plan.Route != PdfPageRoute.NativeTextOnly &&
                            ocrService is AI.MockOcrService && ai?.Value is { } configured &&
                            !configured.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException($"PDF page {plan.PageNumber} needs OCR, but the configured OCR provider is unavailable.");
                        if (plan.Region is not null)
                        {
                            window[i] = await ExtractRegionsAsync(plan, work.FullName, sourcePath, fileName, token);
                            if (checkpoints is not null)
                                await checkpoints.SaveAsync(plan.PageNumber, "docling", window[i], token);
                            return;
                        }
                        window[i] = plan.Route switch
                        {
                            PdfPageRoute.NativeTextOnly => plan.Native,
                            PdfPageRoute.HybridNativeAndFigures => await ProcessHybridPageAsync(
                                plan.PageNumber, plan.Native, plan.Figures, fileName, token),
                            PdfPageRoute.FullPageVisionOcr => await ProcessFullPageVisionAsync(
                                plan, work.FullName, sourcePath, fileName, token),
                            _ => throw new InvalidOperationException("The PDF page route is invalid.")
                        };
                        if (checkpoints is not null)
                        {
                            var route = plan.Route switch
                            {
                                PdfPageRoute.NativeTextOnly => "native",
                                PdfPageRoute.HybridNativeAndFigures => "hybrid",
                                _ => "vision"
                            };
                            await checkpoints.SaveAsync(plan.PageNumber, route, window[i], token);
                        }
                    });

                foreach (var pageSegments in window)
                    results.AddRange(pageSegments);
            }

            return DocumentTextPostProcessor.NormalizeLayout(results, margins, ct);
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private PagePlan PlanPage(Page page, CancellationToken ct)
    {
        var text = TextNormalizer.Normalize(ContentOrderTextExtractor.GetText(page));
        var images = InspectImages(page, ct).ToArray();
        var classification = PdfPageClassifier.Classify(text, page.Width, page.Height,
            images.Select(image => image.Bounds).ToArray(), validFigureCount: 0,
            Limits.ScanCoverageThreshold, Limits.MinCleanNativeCharsPerPage, Limits.MaxNativeTextNoiseRatio);

        var layout = PdfPageAnalysis.Read(page, classification, Limits, ct);
        if (layout.RequiresRaster)
        {
            OcrPageImageData? fallback = null;
            foreach (var candidate in images)
            {
                ct.ThrowIfCancellationRequested();
                if (!FitsVisiblePage(candidate.Bounds, page.Width, page.Height)
                    || PdfPageClassifier.ComputeUnionCoverageRatio(page.Width, page.Height, [candidate.Bounds])
                    < Limits.ScanCoverageThreshold) continue;
                var decoded = DecodeFigure(candidate.Image, new DocumentSourceMeta(Page: page.Number));
                if (decoded is not null && decoded.Bytes.Length <= OcrPageProcessor.MaxImageBytes)
                {
                    fallback = decoded;
                    break;
                }
            }
            return new PagePlan(page.Number, PdfPageRoute.FullPageVisionOcr, [], [], fallback);
        }

        if (classification.ImageCoverageRatio >= Limits.ScanCoverageThreshold)
        {
            // A single full background can have independent overlay figures. Without
            // one, treat the union as a tiled scan rather than OCRing every stripe.
            var overlays = images.Where(image => PdfPageClassifier.ComputeUnionCoverageRatio(
                page.Width, page.Height, [image.Bounds]) < Limits.ScanCoverageThreshold).ToArray();
            images = overlays.Length < images.Length ? overlays : [];
        }
        var figures = ExtractFigures(page, images, ct);
        var route = figures.Count == 0 ? PdfPageRoute.NativeTextOnly : PdfPageRoute.HybridNativeAndFigures;
        return new PagePlan(page.Number, route, layout.Native, figures, null);
    }

    private static bool FitsVisiblePage(PdfRect bounds, double width, double height)
    {
        // PdfPig reports image bounds in page space. Tolerate sub-point rounding at the edges.
        const double tolerance = 0.001;
        return bounds.Left >= -tolerance && bounds.Bottom >= -tolerance
            && bounds.Right <= width + tolerance && bounds.Top <= height + tolerance;
    }

    private static IEnumerable<ImageCandidate> InspectImages(Page page, CancellationToken ct)
    {
        foreach (var image in page.GetImages())
        {
            ct.ThrowIfCancellationRequested();
            if (image.IsImageMask || image.WidthInSamples < 1 || image.HeightInSamples < 1) continue;

            yield return new ImageCandidate(image, PdfPageAnalysis.Bounds(image.BoundingBox));
        }
    }

    private List<OcrPageImageData> ExtractFigures(Page source, IEnumerable<ImageCandidate> candidates, CancellationToken ct)
    {
        var page = source.Number;
        var figures = new List<OcrPageImageData>();
        long totalBytes = 0;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var figureIndex = figures.Count + 1;
            var bounds = candidate.Bounds;
            if (!FitsVisiblePage(bounds, source.Width, source.Height)) continue;
            var metadata = new DocumentSourceMeta(Page: page,
                Bbox: PdfPageAnalysis.SourceBox(source, bounds),
                FigureIndex: figureIndex, ExtractionMethod: DocumentTextPostProcessor.LayoutOcr);
            var image = DecodeFigure(candidate.Image, metadata);
            if (image is null) continue;

            totalBytes += image.Bytes.Length;
            if (figures.Count >= OcrPageProcessor.MaxImages || totalBytes > OcrPageProcessor.MaxImageBytes)
                throw new InvalidDataException("PDF figures exceed the OCR page image budget.");

            if (pageStorage is not null && OcrIngestionScope.CurrentDocumentId is Guid documentId)
            {
                var url = OcrIngestionScope.CurrentAssetAttemptId.HasValue
                    ? $"/api/documents/{documentId:D}/assets/{ObjectOcrPageStorage.AssetName(page, figureIndex - 1, image.MimeType)}"
                    : $"/api/documents/{documentId:D}/pages/{page}/images/{figureIndex}";
                image = image with { SourceMeta = metadata with { FigureUrl = url } };
            }
            figures.Add(image);
        }
        return figures;
    }

    private OcrPageImageData? DecodeFigure(IPdfImage image, DocumentSourceMeta metadata)
    {
        if (image.WidthInSamples < Limits.MinImageDimensionPx || image.HeightInSamples < Limits.MinImageDimensionPx
            || (long)image.WidthInSamples * image.HeightInSamples > MaxImagePixels)
            return null;

        if (image.TryGetPng(out var png))
            return png.Length >= Limits.MinImageBytes ? new OcrPageImageData(png, "image/png", metadata) : null;

        var raw = image.RawMemory;
        if (raw.Length < Math.Max(3, Limits.MinImageBytes) ||
            raw.Span[0] != 0xff || raw.Span[1] != 0xd8 || raw.Span[2] != 0xff)
            return null;
        return new OcrPageImageData(raw.ToArray(), "image/jpeg", metadata);
    }

    private async Task<IReadOnlyList<ParsedSegment>> ProcessHybridPageAsync(int page, IReadOnlyList<ParsedSegment> native,
        IReadOnlyList<OcrPageImageData> figures, string fileName, CancellationToken ct)
    {
        var segments = native.ToList();
        var results = await OcrPageProcessor.ExtractAsync(ocrService, figures, page, $"{fileName} Page {page}", ct);
        segments.AddRange(results.Select((result, index) => OcrPageProcessor.ToSegment(result, figures[index], page))
            .OfType<ParsedSegment>());
        if (figures.Count > 0 && pageStorage is not null && OcrIngestionScope.CurrentDocumentId is Guid doc)
            await pageStorage.SavePageImagesAsync(doc, page, figures, ct);
        return segments;
    }

    private async Task<IReadOnlyList<ParsedSegment>> ProcessFullPageVisionAsync(PagePlan plan, string workDir,
        string sourcePath, string fileName, CancellationToken ct)
    {
        var page = plan.PageNumber;
        var pageImage = plan.FullPageFallback;
        if (fullPageVision is not null)
        {
            try
            {
                pageImage = await fullPageVision.RenderPageAsync(workDir, sourcePath, page, ct);
            }
            catch (ParserToolUnavailableException ex)
            {
                if (pageImage is null)
                    throw new InvalidOperationException($"Adaptive PDF page {page} requires Poppler because no full-page fallback image was decoded.", ex);
            }
        }

        if (pageImage is null)
            throw new InvalidOperationException($"Adaptive PDF page {page} needs Poppler or a decodable full-page image.");
        pageImage = pageImage with { SourceMeta = new DocumentSourceMeta(Page: page,
                ExtractionMethod: DocumentTextPostProcessor.LayoutOcr) };
        var results = await OcrPageProcessor.ExtractAsync(ocrService, [pageImage], page, $"{fileName} Page {page}", ct);
        var segment = OcrPageProcessor.ToSegment(results[0], pageImage, page);
        if (segment is null)
            throw new InvalidDataException($"PDF OCR returned no text for page {page}.");
        if (pageStorage is not null && OcrIngestionScope.CurrentDocumentId is Guid doc)
            await pageStorage.SavePageImagesAsync(doc, page, [pageImage], ct);
        return [segment];
    }

    private void ValidateImageThresholds()
    {
        if (Limits.MinImageDimensionPx < 1 || Limits.MinImageBytes < 1)
            throw new InvalidOperationException("PDF image thresholds must be positive.");
    }

    private sealed record PagePlan(int PageNumber, PdfPageRoute Route, IReadOnlyList<ParsedSegment> Native,
        IReadOnlyList<OcrPageImageData> Figures, OcrPageImageData? FullPageFallback, RegionPage? Region = null);
    private sealed record ImageCandidate(IPdfImage Image, PdfRect Bounds);
}
