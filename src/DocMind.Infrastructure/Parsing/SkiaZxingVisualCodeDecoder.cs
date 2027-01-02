using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using SkiaSharp;
using ZXing;
using ZXing.Common;
using ZXing.SkiaSharp;

namespace DocMind.Infrastructure.Parsing;

/// <summary>
/// Fast, fail-safe CPU barcode and QR code decoder backed by ZXing.Net + SkiaSharp.
/// </summary>
public sealed class SkiaZxingVisualCodeDecoder : IVisualCodeDecoder
{
    private static readonly List<BarcodeFormat> SupportedFormats =
    [
        BarcodeFormat.QR_CODE,
        BarcodeFormat.EAN_13,
        BarcodeFormat.EAN_8,
        BarcodeFormat.UPC_A,
        BarcodeFormat.UPC_E,
        BarcodeFormat.CODE_128,
        BarcodeFormat.CODE_39,
        BarcodeFormat.ITF,
        BarcodeFormat.DATA_MATRIX,
        BarcodeFormat.PDF_417
    ];

    public IReadOnlyList<ExtractedVisualCode> Decode(byte[] imageBytes)
    {
        if (imageBytes is null || imageBytes.Length == 0)
            return [];

        try
        {
            using var bitmap = SKBitmap.Decode(imageBytes);
            if (bitmap is null || bitmap.Width < 16 || bitmap.Height < 16)
                return [];

            var reader = new BarcodeReader
            {
                AutoRotate = true,
                Options = new DecodingOptions
                {
                    TryHarder = true,
                    TryInverted = true,
                    PossibleFormats = SupportedFormats
                }
            };

            var found = new List<ExtractedVisualCode>();
            var multi = reader.DecodeMultiple(bitmap);
            if (multi is { Length: > 0 })
            {
                foreach (var result in multi)
                {
                    if (!string.IsNullOrWhiteSpace(result?.Text))
                        found.Add(new ExtractedVisualCode(result.BarcodeFormat.ToString(), result.Text));
                }
            }
            else
            {
                var single = reader.Decode(bitmap);
                if (!string.IsNullOrWhiteSpace(single?.Text))
                    found.Add(new ExtractedVisualCode(single.BarcodeFormat.ToString(), single.Text));
            }

            return VisualCodeEnrichment.Sanitize(found);
        }
        catch
        {
            // Never fail document ingestion when an image is unreadable or unsupported by ZXing.
            return [];
        }
    }
}
