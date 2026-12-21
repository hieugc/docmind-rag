namespace DocMind.Infrastructure.Options;

public sealed class OcrStorageOptions
{
    public const string SectionName = "OcrStorage";

    /// <summary>
    /// Root directory where per-page scanned images are stored for manual Re-OCR.
    /// </summary>
    public string PageStorePath { get; set; } = Path.Combine(AppContext.BaseDirectory, "staging", "ocr-pages");
}
