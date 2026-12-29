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
                    var xySw = Stopwatch.StartNew();
                    var discardedNoise = detected.Count(r => r.IsNoise);
                    var nonNoise = detected.Where(r => !r.IsNoise).ToArray();
                    var deduped = nonNoise.Distinct().ToArray();
                    var duplicateCount = nonNoise.Length - deduped.Length;
                    var regions = XyCutReadingOrder.Sort(deduped);
                    var xyCutMs = xySw.ElapsedMilliseconds;
                    if (regions.Count > policy.MaxRegionsPerPage)
                        throw new InvalidDataException("Layout page exceeds region budget.");

                    var orderByRegion = new Dictionary<LayoutRegion, int>(regions.Count);
                    for (var idx = 0; idx < regions.Count; idx++) orderByRegion[regions[idx]] = idx;
                    var rawIndexByRegion = new Dictionary<LayoutRegion, int>(deduped.Length);
                    var seenDedup = new HashSet<LayoutRegion>();
                    var rawDetections = new List<OcrRawDetection>(detected.Count);
                    for (var rawIdx = 0; rawIdx < detected.Count; rawIdx++)
                    {
                        var r = detected[rawIdx];
                        var isNoise = r.IsNoise;
                        var isDuplicate = !isNoise && !seenDedup.Add(r);
                        if (!isNoise && !isDuplicate) rawIndexByRegion[r] = rawIdx;
                        int? keptOrder = !isNoise && !isDuplicate && orderByRegion.TryGetValue(r, out var ord) ? ord : null;
                        var mappedRaw = MapRegionFromRotation(r, appliedRotation, image.Width, image.Height);
                        rawDetections.Add(new OcrRawDetection(rawIdx, mappedRaw.RegionType, mappedRaw.Left, mappedRaw.Top,
                            mappedRaw.Right, mappedRaw.Bottom, mappedRaw.Confidence, isNoise, isDuplicate, keptOrder));
                    }

                    var cropSw = Stopwatch.StartNew();
                    var keptRegions = new List<Stage2KeptRegion>(regions.Count);
                    var cropPayloads = new List<(string AssetName, byte[] CropPng)>(regions.Count);
                    var cropMap = new Dictionary<string, byte[]>(regions.Count, StringComparer.Ordinal);
                    var geom = geometry[page - 1];
                    var figure = 0;
                    for (var rIdx = 0; rIdx < regions.Count; rIdx++)
                    {
                        var region = regions[rIdx];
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
                        var rawIdx = rawIndexByRegion.GetValueOrDefault(region, rIdx);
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

    private string ComputeStage2ConfigHash(RuntimePolicy policy)
    {
        var modelSig = GetModelSignature(detector, policy.LayoutModelPath);
        var payload = FormattableString.Invariant(
            $"s2|v3|{modelSig}|{policy.LayoutConfidenceThreshold:R}|{policy.CropPaddingPx}|{policy.MinImageDimensionPx}|{policy.MinImageBytes}|{policy.MaxRegionsPerPage}|{policy.RenderScalePx}|{policy.HighDpiRegionScalePx}");
        return HashPrefix32(payload);
    }

}
