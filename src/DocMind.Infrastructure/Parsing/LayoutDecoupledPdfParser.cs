using System.Diagnostics;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Ocr;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;
using SkiaSharp;
using UglyToad.PdfPig;

namespace DocMind.Infrastructure.Parsing;

public sealed class LayoutDecoupledPdfParser(ILayoutDetector detector, IOcrService ocr,
    IPdfPageRenderer renderer, PdfEngineReadiness readiness, IOcrPageStorage storage,
    IOptions<IngestionOptions> options, IOcrPageDiagnosticsStore? diagnostics = null,
    ISystemSettingsProvider? settingsProvider = null) : IDocumentParser
{
    public bool CanParse(string fileName, string contentType) =>
        Path.GetExtension(fileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
        || contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        if (readiness.UnavailableReason is { } reason) throw new InvalidOperationException("OCR_ENGINE_UNAVAILABLE: " + reason);
        var limits = options.Value;
        var effective = settingsProvider is not null ? await settingsProvider.GetCurrentAsync(ct) : null;
        var cropPaddingPx = effective?.RegionCropPaddingPx ?? limits.RegionCropPaddingPx;
        var maxRegionsPerBatch = effective?.MaxRegionsPerBatch ?? limits.MaxRegionsPerBatch;
        var maxRegionsPerPage = effective?.MaxRegionsPerPage ?? limits.MaxRegionsPerPage;
        var needsReviewThreshold = effective?.NeedsReviewThreshold ?? limits.NeedsReviewThreshold;
        var maxOcrPagesPerFile = effective?.MaxOcrPagesPerFile ?? limits.MaxOcrPagesPerFile;
        var ocrParallelism = effective?.OcrParallelism ?? limits.OcrParallelism;
        var renderScalePx = effective?.RenderScalePx ?? limits.RenderScalePx;
        if (maxRegionsPerBatch is < 1 or > OcrPageProcessor.MaxImages || cropPaddingPx is < 0 or > 200)
            throw new InvalidOperationException("Invalid OCR region limits.");
        var work = Directory.CreateTempSubdirectory("docmind-layout-pdf-");
        try
        {
            var source = Path.Combine(work.FullName, "input.pdf");
            await using (var output = File.Create(source)) await content.CopyToAsync(output, ct);
            using var pdf = PdfDocument.Open(source);
            // PdfPig is used only for geometry, never embedded text extraction.
            var geometry = Enumerable.Range(1, pdf.NumberOfPages).Select(n =>
            {
                var page = pdf.GetPage(n);
                var box = page.CropBox.Bounds;
                return (box.Left, box.Bottom, box.Width, box.Height, Rotation: page.Rotation.Value);
            }).ToArray();
            var checkpoints = OcrIngestionScope.Checkpoints;
            if (checkpoints is not null)
            {
                var policy = OcrIngestionScope.Prompts is { } prompts ? await prompts.PinAsync("ocr.vision", ct) : null;
                await checkpoints.StartAsync(pdf.NumberOfPages, new { Pipeline = "LayoutDecoupledVision", limits.LayoutModelPath,
                    RegionCropPaddingPx = cropPaddingPx, MaxRegionsPerBatch = maxRegionsPerBatch, policy?.Version, policy?.Hash }, ct);
            }
            var results = new IReadOnlyList<ParsedSegment>[pdf.NumberOfPages];
            await Parallel.ForEachAsync(Enumerable.Range(1, pdf.NumberOfPages),
                new ParallelOptions { MaxDegreeOfParallelism = ocrParallelism, CancellationToken = ct }, async (page, token) =>
                {
                    if (checkpoints is not null && await checkpoints.RestoreAsync(page, maxOcrPagesPerFile, token) is { } saved)
                    {
                        results[page - 1] = saved;
                        return;
                    }
                    var pageSw = Stopwatch.StartNew();
                    var png = await renderer.RenderPageAsync(work.FullName, source, page, token);
                    var popplerMs = pageSw.ElapsedMilliseconds;
                    if (storage is ObjectOcrPageStorage objects) await objects.SavePreviewAsync(page, png.Bytes, token);
                    using var image = SKBitmap.Decode(png.Bytes) ?? throw new InvalidDataException("Invalid rendered page.");

                    var onnxSw = Stopwatch.StartNew();
                    var detected = detector is IRawLayoutDetector rawDetector
                        ? await rawDetector.DetectAllAsync(png.Bytes, token)
                        : await detector.DetectAsync(png.Bytes, token);
                    var onnxMs = onnxSw.ElapsedMilliseconds;

                    var xySw = Stopwatch.StartNew();
                    var totalDetected = detected.Count;
                    var discardedNoise = detected.Count(r => r.IsNoise);
                    var nonNoise = detected.Where(r => !r.IsNoise).ToArray();
                    var deduped = nonNoise.Distinct().ToArray();
                    var duplicateCount = nonNoise.Length - deduped.Length;
                    var regions = XyCutReadingOrder.Sort(deduped);
                    var xyCutMs = xySw.ElapsedMilliseconds;
                    if (regions.Count > maxRegionsPerPage) throw new InvalidDataException("Layout page exceeds region budget.");

                    var orderByRegion = new Dictionary<LayoutRegion, int>(regions.Count);
                    for (var idx = 0; idx < regions.Count; idx++)
                        orderByRegion[regions[idx]] = idx;
                    var rawIndexByRegion = new Dictionary<LayoutRegion, int>(deduped.Length);
                    var seenDedup = new HashSet<LayoutRegion>();
                    var rawDetections = new List<OcrRawDetection>(detected.Count);
                    for (var rawIdx = 0; rawIdx < detected.Count; rawIdx++)
                    {
                        var r = detected[rawIdx];
                        var isNoise = r.IsNoise;
                        var isDuplicate = !isNoise && !seenDedup.Add(r);
                        if (!isNoise && !isDuplicate)
                            rawIndexByRegion[r] = rawIdx;
                        int? keptOrder = !isNoise && !isDuplicate && orderByRegion.TryGetValue(r, out var ord) ? ord : null;
                        rawDetections.Add(new OcrRawDetection(rawIdx, r.RegionType, r.Left, r.Top, r.Right, r.Bottom, r.Confidence, isNoise, isDuplicate, keptOrder));
                    }

                    var cropSw = Stopwatch.StartNew();
                    var images = new List<OcrPageImageData>(regions.Count);
                    var assetNames = new string?[regions.Count];
                    var figure = 0;
                    for (var rIdx = 0; rIdx < regions.Count; rIdx++)
                    {
                        var region = regions[rIdx];
                        var left = Math.Clamp((int)Math.Floor(region.Left) - cropPaddingPx, 0, image.Width);
                        var top = Math.Clamp((int)Math.Floor(region.Top) - cropPaddingPx, 0, image.Height);
                        var right = Math.Clamp((int)Math.Ceiling(region.Right) + cropPaddingPx, 0, image.Width);
                        var bottom = Math.Clamp((int)Math.Ceiling(region.Bottom) + cropPaddingPx, 0, image.Height);
                        if (right <= left || bottom <= top) throw new InvalidDataException("Invalid layout crop.");
                        using var crop = new SKBitmap(right - left, bottom - top);
                        if (!image.ExtractSubset(crop, new SKRectI(left, top, right, bottom)))
                            throw new InvalidDataException("Cannot crop layout region.");
                        using var bytes = crop.Encode(SKEncodedImageFormat.Png, 100);
                        var bounds = geometry[page - 1];
                        var bbox = PdfBox(region, image.Width, image.Height, bounds.Left, bounds.Bottom, bounds.Width, bounds.Height, bounds.Rotation);
                        var index = region.RegionType is "figure" or "table" ? ++figure : (int?)null;
                        var assetName = ObjectOcrPageStorage.AssetName(page, images.Count, "image/png");
                        assetNames[rIdx] = assetName;
                        var url = OcrIngestionScope.CurrentDocumentId is Guid document && index.HasValue
                            ? $"/api/documents/{document:D}/assets/{assetName}" : null;
                        images.Add(new OcrPageImageData(bytes.ToArray(), "image/png", new DocumentSourceMeta(
                            Page: page, Bbox: bbox, FigureIndex: index, FigureUrl: url,
                            ExtractionMethod: "LayoutDecoupledVision", RegionType: region.RegionType)));
                    }
                    if (OcrIngestionScope.CurrentDocumentId is Guid id) await storage.SavePageImagesAsync(id, page, images, token);
                    var cropMs = cropSw.ElapsedMilliseconds;

                    var inspectedRegions = Enumerable.Range(0, regions.Count).Select(orderIdx =>
                    {
                        var r = regions[orderIdx];
                        var meta = images[orderIdx].SourceMeta!;
                        var rawIdx = rawIndexByRegion.GetValueOrDefault(r, orderIdx);
                        return new OcrInspectedRegion(
                            orderIdx, rawIdx, r.RegionType, r.Left, r.Top, r.Right, r.Bottom, meta.Bbox, r.Confidence,
                            orderIdx / maxRegionsPerBatch, PromptTaskFor(r.RegionType), null, null,
                            false, 0, "Blocked", null, null, false, assetNames[orderIdx]);
                    }).ToArray();
                    var batchDiagnostics = new List<OcrBatchDiagnostic>();

                    var segments = new List<ParsedSegment>();
                    var cacheHits = 0;
                    var cacheMisses = 0;
                    var pageOutcome = "Ready";
                    string? pageError = null;
                    var ocrSw = Stopwatch.StartNew();
                    try
                    {
                        var batchIndex = 0;
                        foreach (var batch in images.Chunk(maxRegionsPerBatch))
                        {
                            var baseOrder = batchIndex * maxRegionsPerBatch;
                            var orderIndices = Enumerable.Range(baseOrder, batch.Length).ToArray();
                            var telemetry = new OcrBatchTelemetry(batch.Length);
                            try
                            {
                                IReadOnlyList<OcrResult> extracted;
                                using (OcrIngestionScope.BeginBatchTelemetry(telemetry))
                                    extracted = await OcrPageProcessor.ExtractAsync(ocr, batch, page, $"{fileName}, page {page}", token);
                                if (extracted.Count != batch.Length)
                                    throw new InvalidDataException("OCR returned an incomplete region batch.");

                                var batchHits = 0;
                                var batchMisses = 0;
                                var batchOutcome = "Pass";
                                string? batchErr = null;
                                for (var i = 0; i < batch.Length; i++)
                                {
                                    var result = extracted[i];
                                    var regTel = telemetry.Regions[i];
                                    var cacheHit = regTel?.CacheHit ?? result.CacheHit;
                                    if (cacheHit) { cacheHits++; batchHits++; }
                                    else { cacheMisses++; batchMisses++; }

                                    var orderIdx = baseOrder + i;
                                    var regionOutcome = regTel?.Outcome ?? (string.IsNullOrWhiteSpace(result.MarkdownText) ? "Empty" : "Pass");
                                    if (regionOutcome == "Unstructured") { batchOutcome = "Unstructured"; batchErr ??= regTel?.ErrorMessage ?? result.Warning; }
                                    inspectedRegions[orderIdx] = inspectedRegions[orderIdx] with
                                    {
                                        BatchIndex = batchIndex,
                                        PromptTask = regTel?.PromptTask ?? inspectedRegions[orderIdx].PromptTask,
                                        PromptVersion = regTel?.PromptVersion,
                                        PromptHash = regTel?.PromptHash,
                                        CacheHit = cacheHit,
                                        Attempts = regTel?.Attempts ?? (cacheHit ? 0 : 1),
                                        Outcome = regionOutcome,
                                        ErrorMessage = regTel?.ErrorMessage ?? result.Warning,
                                        MarkdownText = result.MarkdownText,
                                        NeedsReview = result.Confidence < needsReviewThreshold,
                                        Confidence = Math.Round(inspectedRegions[orderIdx].Confidence, 4)
                                    };

                                    if (string.IsNullOrWhiteSpace(result.MarkdownText)) continue;
                                    var meta = batch[i].SourceMeta!;
                                    segments.Add(new ParsedSegment(result.MarkdownText, page,
                                        meta.FigureIndex.HasValue ? $"Page {page} — Figure {meta.FigureIndex}" : $"Page {page} — {meta.RegionType}",
                                        true, result.Confidence, result.Confidence < needsReviewThreshold, meta));
                                }
                                batchDiagnostics.Add(new OcrBatchDiagnostic(batchIndex, Math.Max(telemetry.Attempts, batchHits == batch.Length ? 0 : 1),
                                    batchOutcome, batchHits, batchMisses, orderIndices, batchErr));
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                            {
                                pageOutcome = "Failed";
                                pageError = SafePageError(ex);
                                for (var i = 0; i < batch.Length; i++)
                                {
                                    var regTel = telemetry.Regions[i];
                                    var orderIdx = baseOrder + i;
                                    inspectedRegions[orderIdx] = inspectedRegions[orderIdx] with
                                    {
                                        BatchIndex = batchIndex,
                                        PromptTask = regTel?.PromptTask ?? inspectedRegions[orderIdx].PromptTask,
                                        PromptVersion = regTel?.PromptVersion,
                                        PromptHash = regTel?.PromptHash,
                                        CacheHit = regTel?.CacheHit ?? false,
                                        Attempts = Math.Max(regTel?.Attempts ?? 0, Math.Max(telemetry.Attempts, 1)),
                                        Outcome = "Failed",
                                        ErrorMessage = regTel?.ErrorMessage ?? pageError
                                    };
                                }
                                batchDiagnostics.Add(new OcrBatchDiagnostic(batchIndex, Math.Max(telemetry.Attempts, 1),
                                    "Failed", 0, batch.Length, orderIndices, telemetry.BatchError ?? pageError));
                                throw;
                            }
                            batchIndex++;
                        }
                        results[page - 1] = segments;
                        if (checkpoints is not null)
                            await checkpoints.SaveAsync(page, "LayoutDecoupledVision", segments, token,
                                new PdfLayoutStats(totalDetected, discardedNoise, images.Count, cacheHits, duplicateCount));
                    }
                    finally
                    {
                        ocrSw.Stop();
                        if (diagnostics is not null
                            && OcrIngestionScope.CurrentDocumentId is Guid diagDocId
                            && OcrIngestionScope.CurrentTenantId is Guid diagTenantId
                            && !token.IsCancellationRequested)
                        {
                            var pageDiag = new OcrPageDiagnostics(
                                page, image.Width, image.Height, "LayoutDecoupledVision",
                                Path.GetFileName(limits.LayoutModelPath), cropPaddingPx, maxRegionsPerBatch,
                                totalDetected, discardedNoise, duplicateCount, images.Count, cacheHits, cacheMisses,
                                pageOutcome, pageError,
                                new OcrPipelineTimings(popplerMs, onnxMs, xyCutMs, cropMs, ocrSw.ElapsedMilliseconds),
                                rawDetections, inspectedRegions, batchDiagnostics, DateTimeOffset.UtcNow, renderScalePx);
                            await diagnostics.SavePageDiagnosticsAsync(diagTenantId, diagDocId, pageDiag, png.Bytes, CancellationToken.None);
                        }
                    }
                });
            return results.SelectMany(r => r).ToArray();
        }
        finally { work.Delete(recursive: true); }
    }

    public static double[] PdfBox(LayoutRegion region, int pixelWidth, int pixelHeight,
        double left, double bottom, double width, double height, int rotation = 0)
    {
        (double X, double Y) Point(double x, double y) => rotation switch
        {
            0 => (left + x / pixelWidth * width, bottom + (1 - y / pixelHeight) * height),
            90 => (left + y / pixelHeight * width, bottom + x / pixelWidth * height),
            180 => (left + (1 - x / pixelWidth) * width, bottom + y / pixelHeight * height),
            270 => (left + (1 - y / pixelHeight) * width, bottom + (1 - x / pixelWidth) * height),
            _ => throw new InvalidDataException("Unsupported PDF rotation.")
        };
        var a = Point(region.Left, region.Top);
        var b = Point(region.Right, region.Bottom);
        return [Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)];
    }

    private static string PromptTaskFor(string regionType) => regionType switch
    {
        "table" => "ocr.vision.table",
        "isolate_formula" => "ocr.vision.formula",
        "figure" => "ocr.vision.figure",
        _ => "ocr.vision.text"
    };

    private static string SafePageError(Exception ex) => ex switch
    {
        TimeoutException => "Vision OCR call timed out.",
        OcrQuotaExceededException => "OCR page quota exceeded.",
        InvalidDataException => ex.Message.Length > 200 ? ex.Message[..200] : ex.Message,
        _ => $"{ex.GetType().Name}: OCR processing failed."
    };
}
