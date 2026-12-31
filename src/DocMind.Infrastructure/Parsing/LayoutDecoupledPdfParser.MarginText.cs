using DocMind.Application.Abstractions;
using SkiaSharp;

namespace DocMind.Infrastructure.Parsing;

public sealed partial class LayoutDecoupledPdfParser
{
    private static bool LooksLikeMarginText(SKBitmap image, LayoutRegion region)
    {
        var left = Math.Clamp((int)region.Left, 0, image.Width);
        var right = Math.Clamp((int)Math.Ceiling(region.Right), 0, image.Width);
        var top = Math.Clamp((int)region.Top, 0, image.Height);
        var bottom = Math.Clamp((int)Math.Ceiling(region.Bottom), 0, image.Height);
        var width = right - left;
        var height = bottom - top;
        var atFoot = top >= image.Height * .85;
        if ((!atFoot && bottom > image.Height * .15) || width < image.Width * .25
            || height < 8 || height > image.Height * .12) return false;

        // Text forms bands of short, separated strokes. A rule, page number or solid block
        // cannot qualify on width or position alone. Bound the scan even for large renders.
        var step = Math.Max(1, height / 96);
        var consecutive = 0;
        var bands = 0;
        var peak = 0;
        for (var y = top; y < bottom; y += step)
        {
            var runs = 0;
            var ink = 0;
            var wasDark = false;
            for (var x = left; x < right; x++)
            {
                var dark = IsDarkInk(image.GetPixel(x, y));
                if (dark && !wasDark) runs++;
                if (dark) ink++;
                wasDark = dark;
            }
            if (runs < 16 || ink * 2 > width)
            {
                consecutive = 0;
                continue;
            }
            peak = Math.Max(peak, runs);
            if (++consecutive == 3) bands++;
            if (bands >= 2 || (atFoot && consecutive >= 5 && peak >= 48)) return true;
        }
        return false;
    }

    private static int? FindHeaderCellDivider(SKBitmap image, LayoutRegion region)
    {
        var left = Math.Clamp((int)region.Left, 0, image.Width);
        var right = Math.Clamp((int)region.Right, 0, image.Width);
        var top = Math.Clamp((int)region.Top, 0, image.Height);
        var bottom = Math.Clamp((int)region.Bottom, 0, image.Height);
        var width = right - left;
        var height = bottom - top;
        if (bottom > image.Height * .15 || width < image.Width * .5 || height < 18) return null;

        // A nearly full-height rule with multiple glyphs to its right distinguishes
        // a separate identifier cell from the end of a sentence or an empty field.
        for (var x = left + width * 2 / 3; x < right - width / 10; x++)
        {
            var dark = 0;
            for (var y = top; y < bottom; y++)
                if (IsDarkInk(image.GetPixel(x, y))) dark++;
            if (dark < height * .8) continue;

            var textRows = 0;
            for (var y = top; y < bottom; y++)
            {
                var runs = 0;
                var wasDark = false;
                for (var col = x + 2; col < right; col++)
                {
                    var ink = IsDarkInk(image.GetPixel(col, y));
                    if (ink && !wasDark) runs++;
                    wasDark = ink;
                }
                if (runs >= 8 && ++textRows >= 3) return x;
            }
            break;
        }
        return null;
    }

    private static bool IsDarkInk(SKColor color)
        => color.Red * 299 + color.Green * 587 + color.Blue * 114 < 160000;
}
