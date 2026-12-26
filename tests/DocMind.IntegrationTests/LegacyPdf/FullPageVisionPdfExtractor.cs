using DocMind.Domain.Models;

namespace DocMind.Infrastructure.Parsing;

public sealed class FullPageVisionPdfExtractor
{
    internal Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
        (int X, int Y, int Width, int Height)? crop = null)
        => PopplerPdfRenderer.RenderWithPopplerAsync(directory, source, page, ct, crop);
}
