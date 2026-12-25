using System.Diagnostics;
using System.Globalization;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Parsing;

public interface IPdfPageRenderer
{
    Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
        (int X, int Y, int Width, int Height)? crop = null);

    Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
        (int X, int Y, int Width, int Height)? crop, int? scalePxOverride)
        => RenderPageAsync(directory, source, page, ct, crop);
}

public sealed class PopplerPdfRenderer(
    IOptions<IngestionOptions>? options = null,
    ISystemSettingsProvider? settingsProvider = null) : IPdfPageRenderer
{
    private static readonly SemaphoreSlim DefaultSlots = new(2, 2);
    private readonly SemaphoreSlim _slots = options is null
        ? DefaultSlots
        : new SemaphoreSlim(Math.Clamp(options.Value.PopplerConcurrency, 1, 4), Math.Clamp(options.Value.PopplerConcurrency, 1, 4));

    public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
        (int X, int Y, int Width, int Height)? crop = null)
        => RenderPageAsync(directory, source, page, ct, crop, scalePxOverride: null);

    public async Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
        (int X, int Y, int Width, int Height)? crop, int? scalePxOverride)
    {
        var effective = settingsProvider is not null ? await settingsProvider.GetCurrentAsync(ct) : null;
        var baseScale = effective?.RenderScalePx ?? Math.Clamp(options?.Value.RenderScalePx ?? 2000, 800, 4000);
        var scalePx = scalePxOverride is > 0 ? Math.Clamp(scalePxOverride.Value, 800, 4000) : baseScale;
        var timeoutSeconds = effective?.PopplerTimeoutSeconds ?? Math.Clamp(options?.Value.PopplerTimeoutSeconds ?? 15, 5, 120);
        return await RenderWithPopplerAsync(directory, source, page, ct, crop, scalePx, timeoutSeconds, _slots);
    }

    internal static async Task<OcrPageImageData> RenderWithPopplerAsync(
        string directory,
        string source,
        int page,
        CancellationToken ct,
        (int X, int Y, int Width, int Height)? crop = null,
        int scalePx = 2000,
        int timeoutSeconds = 15,
        SemaphoreSlim? slots = null)
    {
        var gate = slots ?? DefaultSlots;
        var pageArgument = page.ToString(CultureInfo.InvariantCulture);
        var prefix = Path.Combine(directory, $"page-{pageArgument}-{Guid.NewGuid():N}");
        var output = prefix + ".png";

        var startInfo = new ProcessStartInfo("pdftoppm") { WorkingDirectory = directory };
        if (crop is { } rect)
        {
            foreach (var argument in new[] { "-x", rect.X.ToString(CultureInfo.InvariantCulture),
                "-y", rect.Y.ToString(CultureInfo.InvariantCulture), "-W", rect.Width.ToString(CultureInfo.InvariantCulture),
                "-H", rect.Height.ToString(CultureInfo.InvariantCulture) })
                startInfo.ArgumentList.Add(argument);
        }

        var scaleArg = Math.Clamp(scalePx, 800, 4000).ToString(CultureInfo.InvariantCulture);
        foreach (var argument in new[] { "-f", pageArgument, "-l", pageArgument, "-cropbox", "-scale-to", scaleArg, "-png", "-singlefile", source, prefix })
            startInfo.ArgumentList.Add(argument);

        await gate.WaitAsync(ct);
        try
        {
            await BoundedParserProcess.RunAsync(startInfo, "Poppler (pdftoppm)", TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 120)), ct);
            if (!File.Exists(output) || new FileInfo(output).Length > OcrPageProcessor.MaxImageBytes)
                throw new InvalidDataException("Poppler did not produce a page image within the OCR budget.");

            return new OcrPageImageData(
                await File.ReadAllBytesAsync(output, ct),
                "image/png",
                new DocumentSourceMeta(Page: page));
        }
        finally
        {
            gate.Release();
            if (File.Exists(output)) File.Delete(output);
        }
    }
}
