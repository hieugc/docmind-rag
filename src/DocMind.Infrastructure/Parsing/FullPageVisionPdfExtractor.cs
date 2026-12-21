using System.Diagnostics;
using System.Globalization;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using UglyToad.PdfPig;

namespace DocMind.Infrastructure.Parsing;

public sealed class FullPageVisionPdfExtractor(IOcrService ocrService, IOcrPageStorage storage) : ILayoutPdfExtractor
{
    private static readonly SemaphoreSlim RasterizerSlots = new(2, 2);

    public async Task<IReadOnlyList<ParsedSegment>> ExtractAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        var work = Directory.CreateTempSubdirectory("docmind-raster-");
        try
        {
            var source = Path.Combine(work.FullName, "input.pdf");
            await using (var target = File.Create(source))
                await content.CopyToAsync(target, ct);

            using var pdf = PdfDocument.Open(source);
            var segments = new List<ParsedSegment>();
            for (var page = 1; page <= pdf.NumberOfPages; page++)
            {
                var image = await RenderPageAsync(work.FullName, source, page, ct);
                var results = await OcrPageProcessor.ExtractAsync(ocrService, [image], page, $"{fileName} Page {page}", ct);
                if (OcrPageProcessor.ToSegment(results[0], image, page) is { } segment)
                    segments.Add(segment);
                if (OcrIngestionScope.CurrentDocumentId is Guid doc)
                    await storage.SavePageImagesAsync(doc, page, [image], ct);
            }
            return segments;
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private static async Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct)
    {
        var prefix = Path.Combine(directory, "page");
        var output = prefix + ".png";
        var pageArgument = page.ToString(CultureInfo.InvariantCulture);
        var startInfo = new ProcessStartInfo("pdftoppm") { WorkingDirectory = directory };
        foreach (var argument in new[] { "-f", pageArgument, "-l", pageArgument, "-scale-to", "2000", "-png", "-singlefile", source, prefix })
            startInfo.ArgumentList.Add(argument);

        await RasterizerSlots.WaitAsync(ct);
        try
        {
            await BoundedParserProcess.RunAsync(startInfo, "Poppler (pdftoppm)", TimeSpan.FromSeconds(15), ct);
            if (!File.Exists(output) || new FileInfo(output).Length > OcrPageProcessor.MaxImageBytes)
                throw new InvalidDataException("Poppler did not produce a page image within the OCR budget.");
            return new OcrPageImageData(await File.ReadAllBytesAsync(output, ct), "image/png");
        }
        finally
        {
            RasterizerSlots.Release();
            File.Delete(output);
        }
    }
}
