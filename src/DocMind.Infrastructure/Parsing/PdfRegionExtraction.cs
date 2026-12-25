using System.Buffers.Binary;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Ocr;
using DocMind.Infrastructure.Options;
using static DocMind.Infrastructure.Parsing.LayoutSidecarPdfExtractor;

namespace DocMind.Infrastructure.Parsing;

public sealed partial class PdfDocumentParser
{
    private sealed record RegionPage(double Width, double Height, int Rotation, PdfRect Crop);
    private sealed record Region(PdfRect Box, double[] Source);

    private async Task<IReadOnlyList<ParsedSegment>> ExtractRegionsAsync(PagePlan plan,
        string directory, string source, string fileName, CancellationToken ct)
    {
        if (layoutSidecar is null || fullPageVision is null || Limits.PdfLayoutSidecarUrl is null)
            throw new InvalidOperationException("Region extraction requires a layout endpoint and Poppler.");
        var number = plan.PageNumber;
        var page = plan.Region!;
        var segments = new List<ParsedSegment>();
        var images = new List<OcrPageImageData>();
        OcrPageImageData raster;
        try
        {
            raster = await fullPageVision.RenderPageAsync(directory, source, number, ct);
            using var png = new MemoryStream(raster.Bytes, writable: false);
            var layout = await layoutSidecar.ConvertAsync(png, ct);
            if (layout.Pages is not { Count: 1 } || layout.Pages.GetValueOrDefault(1)?.Size is not { Width: > 0, Height: > 0 } size)
                throw new InvalidDataException("Invalid sidecar page.");
            var width = BinaryPrimitives.ReadInt32BigEndian(raster.Bytes.AsSpan(16));
            var height = BinaryPrimitives.ReadInt32BigEndian(raster.Bytes.AsSpan(20));
            if (Math.Abs((size.Width / size.Height) / ((double)width / height) - 1) > .01)
                throw new InvalidDataException("Sidecar dimensions do not match the visible page.");

            Region Locate(LayoutText item)
            {
                if (item.Prov is not [{ Page: 1, Box: { } b }] || b.Origin is not (null or "TOPLEFT" or "BOTTOMLEFT"))
                    throw new InvalidDataException("Invalid region provenance.");
                var top = b.Origin == "TOPLEFT" ? size.Height - b.Top : b.Top;
                var bottom = b.Origin == "TOPLEFT" ? size.Height - b.Bottom : b.Bottom;
                if (!(b.Left >= 0 && b.Left < b.Right && b.Right <= size.Width &&
                    bottom >= 0 && bottom < top && top <= size.Height))
                    throw new InvalidDataException("Sidecar region outside page.");
                var rect = new PdfRect(b.Left / size.Width, bottom / size.Height, b.Right / size.Width, top / size.Height);
                return new(rect, PdfPageAnalysis.SourceBox(page.Crop, page.Rotation, new(
                    rect.Left * page.Width, rect.Bottom * page.Height, rect.Right * page.Width, rect.Top * page.Height)));
            }

            var texts = layout.Texts ?? [];
            if (texts.Any(item => item is null) || layout.Tables?.Any(t => t is null) == true ||
                layout.Pictures?.Any(t => t is null) == true)
                throw new InvalidDataException("Invalid sidecar region.");
            foreach (var item in texts.Where(t => t.Label != "formula"))
            {
                var text = TextNormalizer.Normalize(item.Text);
                if (text.Length == 0) continue;
                var region = Locate(item);
                segments.Add(new(text, number, $"Page {number} · {segments.Count + 1}",
                    SourceMeta: new(Page: number, Bbox: region.Source, ExtractionMethod: "docling")));
            }
            var tableNumber = 0;
            foreach (var table in layout.Tables ?? [])
                segments.Add(ReadTable(table.Data, Locate(table), number, ++tableNumber));

            var regions = (layout.Pictures ?? []).Concat(texts.Where(t => t.Label == "formula"))
                .Select(Locate).DistinctBy(r => r.Box).Take(OcrPageProcessor.MaxImages + 1).ToArray();
            if (regions.Length > OcrPageProcessor.MaxImages) throw new InvalidDataException("Too many OCR regions.");
            long bytes = 0;
            foreach (var region in regions)
            {
                var box = region.Box;
                var x = (int)Math.Floor(box.Left * width);
                var y = (int)Math.Floor((1 - box.Top) * height);
                var crop = (x, y, (int)Math.Ceiling(box.Right * width) - x, (int)Math.Ceiling((1 - box.Bottom) * height) - y);
                var image = await fullPageVision.RenderPageAsync(directory, source, number, ct, crop);
                bytes += image.Bytes.Length;
                if (bytes > OcrPageProcessor.MaxImageBytes) throw new InvalidDataException("Region image budget exceeded.");
                string? url = OcrIngestionScope.CurrentDocumentId is Guid id && pageStorage is not null
                    ? OcrIngestionScope.CurrentAssetAttemptId.HasValue
                        ? $"/api/documents/{id:D}/assets/{ObjectOcrPageStorage.AssetName(number, images.Count, image.MimeType)}"
                        : $"/api/documents/{id:D}/pages/{number}/images/{images.Count + 1}" : null;
                images.Add(image with { SourceMeta = new(Page: number, Bbox: region.Source,
                    FigureIndex: images.Count + 1, FigureUrl: url, ExtractionMethod: DocumentTextPostProcessor.LayoutOcr) });
            }
            if (images.Count == 0 && segments.Count == 0 && (plan.Native.Count > 0 || plan.Route == PdfPageRoute.FullPageVisionOcr))
                throw new InvalidDataException("Empty sidecar response.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is InvalidDataException or InvalidOperationException or JsonException or TimeoutException)
        {
            throw new InvalidDataException($"PDF layout extraction failed on page {number}.", ex);
        }

        if (pageStorage is ObjectOcrPageStorage objects)
            await objects.SavePreviewAsync(number, raster.Bytes, ct);
        var result = await ProcessHybridPageAsync(number, segments, images, fileName, ct);
        if (result.Count != segments.Count + images.Count)
            throw new InvalidDataException("Missing OCR region.");
        return result;
    }

    private static ParsedSegment ReadTable(TableData? data, Region region, int page, int index)
    {
        if (data is not { Rows: > 0, Columns: > 0, Cells.Length: > 0 } ||
            (long)data.Rows * data.Columns > 100_000 || data.Columns > 1024)
            throw new InvalidDataException("Invalid layout table dimensions.");
        var grid = Enumerable.Range(0, data.Rows).Select(_ => Enumerable.Repeat("", data.Columns).ToArray()).ToArray();
        var positions = new HashSet<(int, int)>();
        foreach (var cell in data.Cells)
        {
            if (cell is null || (uint)cell.Row >= data.Rows || (uint)cell.Column >= data.Columns || !positions.Add((cell.Row, cell.Column)))
                throw new InvalidDataException("Invalid table cell.");
            grid[cell.Row][cell.Column] = TextNormalizer.Normalize(cell.Text).Replace('\n', ' ');
        }
        var header = data.Cells.Any(c => c.Row == 0 && c.Header);
        var rows = grid.Select((cells, i) => new ParsedTableRow(i + 1, cells)).ToList();
        if (!header) rows.Insert(0, new(0, Enumerable.Range(1, data.Columns).Select(i => $"Column {i}").ToArray()));
        var name = $"Page {page} Table {index}";
        var lines = rows.Select(row => "| " + string.Join(" | ", row.Cells.Select(v => v.Replace("|", "\\|"))) + " |").ToList();
        lines.Insert(1, "|" + string.Concat(Enumerable.Repeat("---|", data.Columns)));
        var meta = new DocumentSourceMeta(Page: page, Bbox: region.Source, Sheet: name,
            RowStart: rows[0].RowNumber, RowEnd: data.Rows, ExtractionMethod: "docling-table");
        return new(string.Join('\n', lines), page, name, SourceMeta: meta,
            NeedsReview: !header || data.Cells.Any(c => c.RowSpan > 1 || c.ColumnSpan > 1),
            TreePath: [new($"page-{page}", DocumentNodeType.Page, $"Page {page}", new(Page: page)),
                new($"table-{index}", DocumentNodeType.Table, name, meta)], Table: new(name, rows));
    }
}
