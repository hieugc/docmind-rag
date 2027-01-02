namespace DocMind.Application.Abstractions;

public sealed record ExtractedVisualCode(string Format, string Value);

/// <summary>
/// Deterministic CPU barcode and QR code decoder run before or alongside Vision OCR
/// so 1D/2D machine-readable codes (EAN-13, Code 128, QR, etc.) are never misread by VLMs.
/// </summary>
public interface IVisualCodeDecoder
{
    IReadOnlyList<ExtractedVisualCode> Decode(byte[] imageBytes);
}
