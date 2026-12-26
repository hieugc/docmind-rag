using DocMind.Domain.Models;

namespace DocMind.Infrastructure.Parsing;

public interface IPdfPageRenderer
{
    Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
        (int X, int Y, int Width, int Height)? crop = null);

    Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
        (int X, int Y, int Width, int Height)? crop, int? scalePxOverride)
        => RenderPageAsync(directory, source, page, ct, crop);
}
