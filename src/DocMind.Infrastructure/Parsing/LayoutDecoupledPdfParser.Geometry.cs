using System.Security.Cryptography;
using System.Text;
using DocMind.Application.Abstractions;
using SkiaSharp;

namespace DocMind.Infrastructure.Parsing;

public sealed partial class LayoutDecoupledPdfParser
{
    private static Task<IReadOnlyList<LayoutRegion>> DetectRegionsAsync(
        ILayoutDetector detector, byte[] pngBytes, CancellationToken ct)
        => detector is IRawLayoutDetector rawDetector
            ? rawDetector.DetectAllAsync(pngBytes, ct)
            : detector.DetectAsync(pngBytes, ct);

    private static async Task<(SKBitmap? RotatedBitmap, int RotationDegrees, IReadOnlyList<LayoutRegion> Detected)> TryRecoverEmptyLayoutAsync(
        ILayoutDetector detector,
        SKBitmap original,
        IReadOnlyList<LayoutRegion> originalDetected,
        CancellationToken ct)
    {
        foreach (var deg in new[] { 180, 90, 270 })
        {
            var rotated = RotateBitmap(original, deg);
            try
            {
                using var encoded = rotated.Encode(SKEncodedImageFormat.Png, 100)
                    ?? throw new InvalidDataException("Cannot encode rotated layout image.");
                var candidate = await DetectRegionsAsync(detector, encoded.ToArray(), ct);
                if (candidate.Any(r => !r.IsNoise))
                    return (rotated, deg, candidate);
                rotated.Dispose();
            }
            catch
            {
                rotated.Dispose();
                throw;
            }
        }

        // Fall back to a single low-confidence full-page region so non-blank scans still enter Vision OCR instead of failing empty.
        var fallback = new LayoutRegion("plain_text", 0, 0, original.Width, original.Height, 0.50);
        return (null, 0, [.. originalDetected, fallback]);
    }

    private static bool HasVisualContent(SKBitmap image)
    {
        if (image.Width < 4 || image.Height < 4) return false;
        const int grid = 48;
        var stepX = Math.Max(1, image.Width / grid);
        var stepY = Math.Max(1, image.Height / grid);
        Span<int> hist = stackalloc int[256];
        var total = 0;
        for (var y = 0; y < image.Height; y += stepY)
        {
            for (var x = 0; x < image.Width; x += stepX)
            {
                var c = image.GetPixel(x, y);
                var luma = Math.Clamp((77 * c.Red + 150 * c.Green + 29 * c.Blue) >> 8, 0, 255);
                hist[luma]++;
                total++;
            }
        }

        var cumulative = 0;
        var median = 255;
        var half = total / 2;
        for (var i = 0; i < 256; i++)
        {
            cumulative += hist[i];
            if (cumulative > half)
            {
                median = i;
                break;
            }
        }

        var distinct = 0;
        for (var i = 0; i < 256; i++)
        {
            if (hist[i] > 0 && Math.Abs(i - median) >= 36)
                distinct += hist[i];
        }
        return distinct >= 6;
    }

    private static SKBitmap RotateBitmap(SKBitmap source, int degrees)
    {
        var swap = degrees is 90 or 270;
        var rotated = new SKBitmap(swap ? source.Height : source.Width, swap ? source.Width : source.Height);
        using var canvas = new SKCanvas(rotated);
        switch (degrees)
        {
            case 180:
                canvas.Translate(source.Width, source.Height);
                canvas.RotateDegrees(180);
                break;
            case 90:
                canvas.Translate(source.Height, 0);
                canvas.RotateDegrees(90);
                break;
            case 270:
                canvas.Translate(0, source.Width);
                canvas.RotateDegrees(270);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(degrees));
        }
        using var img = SKImage.FromBitmap(source);
        canvas.DrawImage(img, 0f, 0f, SKSamplingOptions.Default);
        return rotated;
    }

    private static LayoutRegion MapRegionFromRotation(LayoutRegion region, int rotDeg, int stage1Width, int stage1Height) => rotDeg switch
    {
        0 => region,
        180 => region with
        {
            Left = Math.Clamp(stage1Width - region.Right, 0, stage1Width),
            Top = Math.Clamp(stage1Height - region.Bottom, 0, stage1Height),
            Right = Math.Clamp(stage1Width - region.Left, 0, stage1Width),
            Bottom = Math.Clamp(stage1Height - region.Top, 0, stage1Height)
        },
        90 => region with
        {
            Left = Math.Clamp(region.Top, 0, stage1Width),
            Top = Math.Clamp(stage1Height - region.Right, 0, stage1Height),
            Right = Math.Clamp(region.Bottom, 0, stage1Width),
            Bottom = Math.Clamp(stage1Height - region.Left, 0, stage1Height)
        },
        270 => region with
        {
            Left = Math.Clamp(stage1Width - region.Bottom, 0, stage1Width),
            Top = Math.Clamp(region.Left, 0, stage1Height),
            Right = Math.Clamp(stage1Width - region.Top, 0, stage1Width),
            Bottom = Math.Clamp(region.Right, 0, stage1Height)
        },
        _ => throw new ArgumentOutOfRangeException(nameof(rotDeg))
    };

    private static string GetModelSignature(ILayoutDetector detector, string modelPath)
    {
        if (!string.IsNullOrWhiteSpace(modelPath) && File.Exists(modelPath))
        {
            var info = new FileInfo(modelPath);
            var key = (info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
            return ModelHashCache.GetOrAdd(key, static k =>
            {
                using var fs = File.OpenRead(k.Path);
                return Convert.ToHexStringLower(SHA256.HashData(fs));
            });
        }
        return detector.GetType().FullName ?? "detector";
    }

    private static string HashPrefix32(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];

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

}
