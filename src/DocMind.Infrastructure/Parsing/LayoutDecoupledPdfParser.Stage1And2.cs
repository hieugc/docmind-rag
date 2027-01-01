using System.Diagnostics;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Ocr;
using SkiaSharp;
using UglyToad.PdfPig;

namespace DocMind.Infrastructure.Parsing;

public sealed partial class LayoutDecoupledPdfParser
{
    private async Task ExecuteStage1RenderAsync(
        string pdfPath,
        string workDir,
        PageGeometry[] geometry,
        RuntimePolicy policy,
        PdfStageRunContext? stageCtx,
        IPdfStageStore? stageStore,
        Stage1PageArtifact[] artifacts,
        byte[]?[] pngCache,
        CancellationToken ct)
    {
        var totalPages = geometry.Length;
        stageCtx?.Tracker.SetActive(IngestionStage.Render);
        if (stageCtx is not null) await stageCtx.ReportAsync(null, ct);

        await Parallel.ForEachAsync(Enumerable.Range(1, totalPages),
            new ParallelOptions { MaxDegreeOfParallelism = policy.PopplerConcurrency, CancellationToken = ct },
            async (page, token) =>
            {
                if (stageStore is not null && stageCtx is not null)
                {
                    var cached = await stageStore.TryGetStage1PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, policy.RenderScalePx, page, token);
                    if (cached is not null)
                    {
                        artifacts[page - 1] = cached;
                        stageCtx.Tracker.RecordPage(IngestionStage.Render, cached: true, 0);
                        await stageCtx.ReportAsync(null, token);
                        return;
                    }
                }

                var sw = Stopwatch.StartNew();
                var png = await renderer.RenderPageAsync(workDir, pdfPath, page, token);
                sw.Stop();
                var imgInfo = SKBitmap.DecodeBounds(png.Bytes);
                if (imgInfo.Width <= 0 || imgInfo.Height <= 0)
                    throw new InvalidDataException("Invalid rendered page.");

                var geom = geometry[page - 1];
                var artifact = new Stage1PageArtifact(
                    page, geom.Width, geom.Height, geom.Left, geom.Bottom, imgInfo.Width, imgInfo.Height,
                    string.Empty, string.Empty, png.Bytes.LongLength, sw.ElapsedMilliseconds);

                if (stageStore is not null && stageCtx is not null)
                {
                    await stageStore.SaveStage1PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, policy.RenderScalePx, artifact, png.Bytes, token);
                    artifact = await stageStore.TryGetStage1PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, policy.RenderScalePx, page, token) ?? artifact;
                }
                else
                {
                    pngCache[page - 1] = png.Bytes;
                }

                artifacts[page - 1] = artifact;
                if (stageCtx is not null)
                {
                    stageCtx.Tracker.RecordPage(IngestionStage.Render, cached: false, sw.ElapsedMilliseconds);
                    await stageCtx.ReportAsync(null, token);
                }
            });
    }

    private async Task ExecuteStage2LayoutAsync(
        string pdfPath,
        string workDir,
        PageGeometry[] geometry,
        RuntimePolicy policy,
        string stage2Hash,
        PdfStageRunContext? stageCtx,
        IPdfStageStore? stageStore,
        Stage1PageArtifact[] stage1Artifacts,
        byte[]?[] stage1Pngs,
        Stage2PageArtifact[] artifacts,
        Dictionary<string, byte[]>?[] inMemCrops,
        byte[]?[] inMemPreviews,
        CancellationToken ct)
    {
        var totalPages = geometry.Length;
        stageCtx?.Tracker.SetActive(IngestionStage.Layout);
        if (stageCtx is not null) await stageCtx.ReportAsync(null, ct);

        await Parallel.ForEachAsync(Enumerable.Range(1, totalPages),
            new ParallelOptions { MaxDegreeOfParallelism = policy.OcrParallelism, CancellationToken = ct },
            async (page, token) =>
            {
                if (stageStore is not null && stageCtx is not null)
                {
                    var cached = await stageStore.TryGetStage2PageAsync(
                        stageCtx.TenantId, stageCtx.ContentHash, stage2Hash, page, token);
                    if (cached is not null)
                    {
                        artifacts[page - 1] = cached;
                        stage1Pngs[page - 1] = null;
                        stageCtx.Tracker.RecordPage(IngestionStage.Layout, cached: true, 0);
                        await stageCtx.ReportAsync(null, token);
                        return;
                    }
                }

                var pagePng = stage1Pngs[page - 1];
                if (pagePng is null && stageStore is not null)
                    pagePng = await stageStore.OpenStage1ImageAsync(stage1Artifacts[page - 1], token);
                if (pagePng is null)
                    throw new InvalidDataException($"Stage 1 rendered image missing for page {page}.");
                stage1Pngs[page - 1] = null; // Release Stage 1 buffer once Stage 2 picks it up.

                using var image = SKBitmap.Decode(pagePng) ?? throw new InvalidDataException("Invalid rendered page.");

                var onnxSw = Stopwatch.StartNew();
                var detected = await DetectRegionsAsync(detector, pagePng, token);
                var appliedRotation = 0;
                SKBitmap? rotatedBitmap = null;
                try
                {
                    if (!detected.Any(r => !r.IsNoise) && HasVisualContent(image))
                    {
                        var recovered = await TryRecoverEmptyLayoutAsync(detector, image, detected, token);
                        rotatedBitmap = recovered.RotatedBitmap;
                        appliedRotation = recovered.RotationDegrees;
                        detected = recovered.Detected;
                    }
                    var onnxMs = onnxSw.ElapsedMilliseconds;

                    var workImage = rotatedBitmap ?? image;
                    var original = detected;
                    detected = RescueSignalAbandonRegions(original, workImage);
                    var xySw = Stopwatch.StartNew();
                    var discardedNoise = detected.Count(r => r.IsNoise);
                    var (keptByRaw, firstIndex) = DeduplicateOverlappingRegions(detected, original);
                    var duplicateCount = detected.Count - discardedNoise - keptByRaw.Count;
                    var ordered = XyCutReadingOrder.Sort(keptByRaw.Keys.ToArray());
                    if (ordered.Count > policy.MaxRegionsPerPage)
                        throw new InvalidDataException("Layout page exceeds region budget.");

                    var orderByRegion = new Dictionary<LayoutRegion, int>(ordered.Count);
                    var regions = new List<(LayoutRegion Region, int RawIndex)>(ordered.Count);
                    var spare = policy.MaxRegionsPerPage - ordered.Count;
                    foreach (var r in ordered)
                    {
                        var rawIndex = firstIndex[r];
                        orderByRegion[r] = regions.Count;
                        // A detector box can span a whole form heading. Keep both crops tied to
                        // its original index, with KeptOrderIndex pointing to the first crop.
                        if (spare > 0 && original[rawIndex].RegionType == "abandon" && r.RegionType == "plain_text"
                            && FindHeaderCellDivider(workImage, r) is int divider)
                        {
                            regions.Add((r with { Right = divider }, rawIndex));
                            regions.Add((r with { Left = divider }, rawIndex));
                            spare--;
                        }
                        else regions.Add((r, rawIndex));
                    }
                    var xyCutMs = xySw.ElapsedMilliseconds;
                    var rawDetections = new List<OcrRawDetection>(detected.Count);
                    for (var rawIdx = 0; rawIdx < detected.Count; rawIdx++)
                    {
                        var r = detected[rawIdx];
                        var isNoise = r.IsNoise;
                        var isDuplicate = !isNoise && (!firstIndex.TryGetValue(r, out var ownerIdx) || ownerIdx != rawIdx);
                        int? keptOrder = !isNoise && !isDuplicate && orderByRegion.TryGetValue(r, out var ord) ? ord : null;
                        var mappedRaw = MapRegionFromRotation(r, appliedRotation, image.Width, image.Height);
                        var rawType = original[rawIdx].RegionType;
                        var reason = rawType == r.RegionType ? null
                            : r.RegionType == "figure" ? "StampOrBarcode" : "MarginText";
                        rawDetections.Add(new OcrRawDetection(rawIdx, rawType, mappedRaw.Left, mappedRaw.Top,
                            mappedRaw.Right, mappedRaw.Bottom, mappedRaw.Confidence, isNoise, isDuplicate, keptOrder, reason));
                    }

                    var cropSw = Stopwatch.StartNew();
                    var keptRegions = new List<Stage2KeptRegion>(regions.Count);
                    var cropPayloads = new List<(string AssetName, byte[] CropPng)>(regions.Count);
                    var cropMap = new Dictionary<string, byte[]>(regions.Count, StringComparer.Ordinal);
                    var geom = geometry[page - 1];
                    var figure = 0;
                    for (var rIdx = 0; rIdx < regions.Count; rIdx++)
                    {
                        var (region, rawIdx) = regions[rIdx];
                        var left = Math.Clamp((int)Math.Floor(region.Left) - policy.CropPaddingPx, 0, workImage.Width);
                        var top = Math.Clamp((int)Math.Floor(region.Top) - policy.CropPaddingPx, 0, workImage.Height);
                        var right = Math.Clamp((int)Math.Ceiling(region.Right) + policy.CropPaddingPx, 0, workImage.Width);
                        var bottom = Math.Clamp((int)Math.Ceiling(region.Bottom) + policy.CropPaddingPx, 0, workImage.Height);
                        if (right <= left || bottom <= top) throw new InvalidDataException("Invalid layout crop.");
                        using var crop = new SKBitmap(right - left, bottom - top);
                        if (!workImage.ExtractSubset(crop, new SKRectI(left, top, right, bottom)))
                            throw new InvalidDataException("Cannot crop layout region.");
                        using var encoded = crop.Encode(SKEncodedImageFormat.Png, 100);
                        var cropBytes = encoded.ToArray();
                        if (appliedRotation == 0
                            && policy.HighDpiRegionScalePx > policy.RenderScalePx
                            && region.RegionType is "table" or "isolate_formula"
                            && File.Exists(pdfPath))
                        {
                            cropBytes = await TryRenderHighDpiCropAsync(
                                pdfPath, workDir, page, image.Width, image.Height, region, policy, cropBytes, token);
                        }
                        var stage1Region = MapRegionFromRotation(region, appliedRotation, image.Width, image.Height);
                        var bbox = PdfBox(stage1Region, image.Width, image.Height, geom.Left, geom.Bottom, geom.Width, geom.Height, geom.Rotation);
                        var figIndex = stage1Region.RegionType is "figure" or "table" ? ++figure : (int?)null;
                        var assetName = ObjectOcrPageStorage.AssetName(page, rIdx, "image/png");
                        keptRegions.Add(new Stage2KeptRegion(
                            rIdx, rawIdx, stage1Region.RegionType, stage1Region.Left, stage1Region.Top, stage1Region.Right, stage1Region.Bottom,
                            bbox, stage1Region.Confidence, figIndex, assetName, string.Empty, string.Empty, cropBytes.LongLength));
                        cropPayloads.Add((assetName, cropBytes));
                        cropMap[assetName] = cropBytes;
                    }
                    var cropMs = cropSw.ElapsedMilliseconds;

                    var artifact = new Stage2PageArtifact(
                        page, image.Width, image.Height, discardedNoise, duplicateCount, onnxMs, xyCutMs, cropMs,
                        string.Empty, string.Empty, pagePng.LongLength, rawDetections, keptRegions);

                    if (stageStore is not null && stageCtx is not null)
                    {
                        await stageStore.SaveStage2PageAsync(
                            stageCtx.TenantId, stageCtx.ContentHash, stage2Hash, artifact, pagePng, cropPayloads, token);
                        artifact = await stageStore.TryGetStage2PageAsync(
                            stageCtx.TenantId, stageCtx.ContentHash, stage2Hash, page, token) ?? artifact;
                    }
                    else
                    {
                        inMemCrops[page - 1] = cropMap;
                        inMemPreviews[page - 1] = pagePng;
                    }

                    artifacts[page - 1] = artifact;
                    if (stageCtx is not null)
                    {
                        stageCtx.Tracker.RecordPage(IngestionStage.Layout, cached: false, onnxMs + xyCutMs + cropMs);
                        await stageCtx.ReportAsync(null, token);
                    }
                }
                finally
                {
                    rotatedBitmap?.Dispose();
                }
            });
    }

    private static IReadOnlyList<LayoutRegion> RescueSignalAbandonRegions(
        IReadOnlyList<LayoutRegion> detected, SKBitmap image)
    {
        if (detected.Count == 0 || image.Width <= 0 || image.Height <= 0)
            return detected;

        LayoutRegion[]? rewritten = null;
        for (var i = 0; i < detected.Count; i++)
        {
            var r = detected[i];
            if (!string.Equals(r.RegionType, "abandon", StringComparison.Ordinal))
                continue;
            var type = LooksLikeStampOrBarcode(image, r) ? "figure"
                : LooksLikeMarginText(image, r) ? "plain_text" : null;
            if (type is null) continue;

            rewritten ??= detected.ToArray();
            rewritten[i] = r with { RegionType = type };
        }
        return rewritten ?? detected;
    }

    private static bool LooksLikeStampOrBarcode(SKBitmap image, LayoutRegion region)
    {
        var left = Math.Clamp((int)Math.Floor(region.Left), 0, image.Width - 1);
        var top = Math.Clamp((int)Math.Floor(region.Top), 0, image.Height - 1);
        var right = Math.Clamp((int)Math.Ceiling(region.Right), left + 1, image.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(region.Bottom), top + 1, image.Height);
        var w = right - left;
        var h = bottom - top;
        if (w < 24 || h < 14) return false;

        // 1) Colored ink stamp/seal check (red, blue, green stamps have strong chromatic saturation).
        var stepX = Math.Max(1, w / 96);
        var stepY = Math.Max(1, h / 96);
        var inkPixels = 0;
        var coloredPixels = 0;
        for (var y = top; y < bottom; y += stepY)
        {
            for (var x = left; x < right; x += stepX)
            {
                var px = image.GetPixel(x, y);
                if (px.Red >= 230 && px.Green >= 230 && px.Blue >= 230) continue;
                inkPixels++;
                var max = Math.Max(px.Red, Math.Max(px.Green, px.Blue));
                var min = Math.Min(px.Red, Math.Min(px.Green, px.Blue));
                if (max - min >= 45) coloredPixels++;
            }
        }
        if (inkPixels >= 40 && coloredPixels >= 24 && (double)coloredPixels / inkPixels >= 0.08)
            return true;

        // 2) Vertical barcode check: wide band with dense alternating vertical dark/light columns
        // consistent across multiple horizontal scanlines.
        if (w >= 60 && h >= 20 && w >= h * 1.4)
        {
            int[] ys = [top + (int)(h * 0.35), top + (int)(h * 0.50), top + (int)(h * 0.65)];
            var minTransitions = int.MaxValue;
            var consistentCols = 0;
            var sampledCols = 0;
            for (var line = 0; line < ys.Length; line++)
            {
                var transitions = 0;
                var prevDark = IsDark(image.GetPixel(left, ys[line]));
                for (var x = left + 1; x < right; x++)
                {
                    var curDark = IsDark(image.GetPixel(x, ys[line]));
                    if (curDark != prevDark)
                    {
                        transitions++;
                        prevDark = curDark;
                    }
                }
                if (transitions < minTransitions) minTransitions = transitions;
            }
            if (minTransitions >= 20)
            {
                for (var x = left; x < right; x++)
                {
                    sampledCols++;
                    var d0 = IsDark(image.GetPixel(x, ys[0]));
                    var d1 = IsDark(image.GetPixel(x, ys[1]));
                    var d2 = IsDark(image.GetPixel(x, ys[2]));
                    if (d0 == d1 && d1 == d2) consistentCols++;
                }
                if (sampledCols > 0 && (double)consistentCols / sampledCols >= 0.72)
                    return true;
            }
        }

        return false;

        static bool IsDark(SKColor px) => (px.Red * 299 + px.Green * 587 + px.Blue * 114) / 1000 < 160;
    }

    private async Task<byte[]> TryRenderHighDpiCropAsync(
        string pdfPath,
        string workDir,
        int page,
        int stage1WidthPx,
        int stage1HeightPx,
        LayoutRegion region,
        RuntimePolicy policy,
        byte[] fallbackCropBytes,
        CancellationToken ct)
    {
        var maxDim = Math.Max(stage1WidthPx, stage1HeightPx);
        if (maxDim <= 0) return fallbackCropBytes;

        var scale = (double)policy.HighDpiRegionScalePx / maxDim;
        var scaledPageW = (int)Math.Round(stage1WidthPx * scale);
        var scaledPageH = (int)Math.Round(stage1HeightPx * scale);
        if (scaledPageW <= 0 || scaledPageH <= 0) return fallbackCropBytes;

        var pad = (int)Math.Round(policy.CropPaddingPx * scale);
        var x = Math.Clamp((int)Math.Floor(region.Left * scale) - pad, 0, Math.Max(0, scaledPageW - 1));
        var y = Math.Clamp((int)Math.Floor(region.Top * scale) - pad, 0, Math.Max(0, scaledPageH - 1));
        var r = Math.Clamp((int)Math.Ceiling(region.Right * scale) + pad, x + 1, scaledPageW);
        var b = Math.Clamp((int)Math.Ceiling(region.Bottom * scale) + pad, y + 1, scaledPageH);
        var cropRect = (x, y, Math.Max(1, r - x), Math.Max(1, b - y));

        try
        {
            var rendered = await renderer.RenderPageAsync(workDir, pdfPath, page, ct, cropRect, policy.HighDpiRegionScalePx);
            if (rendered.Bytes.Length == 0 || rendered.Bytes.LongLength > OcrPageProcessor.MaxImageBytes)
                return fallbackCropBytes;
            var info = SKBitmap.DecodeBounds(rendered.Bytes);
            return info.Width > 0 && info.Height > 0 ? rendered.Bytes : fallbackCropBytes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return fallbackCropBytes;
        }
    }

    private static (Dictionary<LayoutRegion, int> Kept, Dictionary<LayoutRegion, int> FirstIndex) DeduplicateOverlappingRegions(
        IReadOnlyList<LayoutRegion> detected,
        IReadOnlyList<LayoutRegion> original)
    {
        // Deduplicate both exact value duplicates and high-overlap geometric duplicates (IoU >= 0.85)
        // across different confidence scores or rescued abandon detections, preferring native higher-confidence boxes.
        var candidates = new List<(LayoutRegion Region, int RawIndex, bool Rescued)>();
        for (var i = 0; i < detected.Count; i++)
        {
            if (detected[i].IsNoise) continue;
            var rescued = !string.Equals(original[i].RegionType, detected[i].RegionType, StringComparison.Ordinal);
            candidates.Add((detected[i], i, rescued));
        }

        var ordered = candidates
            .OrderBy(c => c.Rescued ? 1 : 0)
            .ThenByDescending(c => c.Region.Confidence)
            .ThenBy(c => c.RawIndex)
            .ToArray();

        var kept = new Dictionary<LayoutRegion, int>();
        var keptList = new List<(LayoutRegion Region, int RawIndex)>();
        foreach (var cand in ordered)
        {
            if (keptList.Any(existing => ComputeIoU(existing.Region, cand.Region) >= 0.85))
                continue;
            if (kept.TryAdd(cand.Region, cand.RawIndex))
                keptList.Add((cand.Region, cand.RawIndex));
        }

        return (kept, kept);
    }

    private static double ComputeIoU(LayoutRegion a, LayoutRegion b)
    {
        var interLeft = Math.Max(a.Left, b.Left);
        var interTop = Math.Max(a.Top, b.Top);
        var interRight = Math.Min(a.Right, b.Right);
        var interBottom = Math.Min(a.Bottom, b.Bottom);
        var interW = Math.Max(0d, interRight - interLeft);
        var interH = Math.Max(0d, interBottom - interTop);
        var interArea = interW * interH;
        if (interArea <= 0d) return 0d;
        var areaA = Math.Max(0d, a.Right - a.Left) * Math.Max(0d, a.Bottom - a.Top);
        var areaB = Math.Max(0d, b.Right - b.Left) * Math.Max(0d, b.Bottom - b.Top);
        var union = areaA + areaB - interArea;
        return union <= 0d ? 0d : interArea / union;
    }

    private string ComputeStage2ConfigHash(RuntimePolicy policy)
    {
        var modelSig = GetModelSignature(detector, policy.LayoutModelPath);
        var payload = FormattableString.Invariant(
            $"s2|v6|{modelSig}|{policy.LayoutConfidenceThreshold:R}|{policy.CropPaddingPx}|{policy.MinImageDimensionPx}|{policy.MinImageBytes}|{policy.MaxRegionsPerPage}|{policy.RenderScalePx}|{policy.HighDpiRegionScalePx}");
        return HashPrefix32(payload);
    }

}
