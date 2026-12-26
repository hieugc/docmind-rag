using System.Buffers;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Parsing;

public sealed class LayoutSidecarPdfExtractor(IHttpClientFactory clients, IOptions<IngestionOptions> options)
{
    private const int MaxResponseBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal async Task<Layout> ConvertAsync(Stream content, CancellationToken ct)
    {
        var endpoint = options.Value.PdfLayoutSidecarUrl;
        if (endpoint is null || !endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https")
            || endpoint.UserInfo.Length > 0 || endpoint.Fragment.Length > 0)
            throw new InvalidOperationException("Ingestion:PdfLayoutSidecarUrl must be a Docling HTTP conversion endpoint.");

        using var client = clients.CreateClient(nameof(LayoutSidecarPdfExtractor));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var pdf = new StreamContent(content);
            pdf.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            using var body = new MultipartFormDataContent
            {
                { pdf, "files", "input.png" },
                { new StringContent("json"), "to_formats" },
                { new StringContent("placeholder"), "image_export_mode" }
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = body };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = await ReadBoundedAsync(stream, deadline.Token);
            var result = await JsonSerializer.DeserializeAsync<ConversionResult>(buffer, JsonOptions, deadline.Token);
            if (result?.Status != "success" || result.Document?.JsonContent is not { } layout)
                throw new InvalidDataException("PDF layout sidecar did not return a converted document.");

            return layout;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("PDF layout sidecar timed out.");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException("PDF layout sidecar request failed.", ex);
        }
    }

    private static async Task<MemoryStream> ReadBoundedAsync(Stream input, CancellationToken ct)
    {
        var result = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer, ct)) > 0)
            {
                if (result.Length + count > MaxResponseBytes)
                    throw new InvalidDataException("PDF layout sidecar response exceeded the size limit.");
                result.Write(buffer, 0, count);
            }
            result.Position = 0;
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private sealed record ConversionResult(string? Status, ConvertedDocument? Document);
    private sealed record ConvertedDocument([property: JsonPropertyName("json_content")] Layout? JsonContent);
    internal sealed record Layout(LayoutText[]? Texts, LayoutText[]? Pictures, LayoutText[]? Tables,
        Dictionary<int, LayoutPage>? Pages);
    internal sealed record LayoutPage(LayoutSize Size);
    internal sealed record LayoutSize(double Width, double Height);
    internal sealed record LayoutText(string? Text, Provenance[]? Prov, string? Label, TableData? Data);
    internal sealed record TableData([property: JsonPropertyName("num_rows")] int Rows,
        [property: JsonPropertyName("num_cols")] int Columns, [property: JsonPropertyName("table_cells")] Cell[] Cells);
    internal sealed record Cell(string? Text, [property: JsonPropertyName("start_row_offset_idx")] int Row,
        [property: JsonPropertyName("start_col_offset_idx")] int Column,
        [property: JsonPropertyName("column_header")] bool Header,
        [property: JsonPropertyName("row_span")] int RowSpan = 1,
        [property: JsonPropertyName("col_span")] int ColumnSpan = 1);
    internal sealed record Provenance([property: JsonPropertyName("page_no")] int Page,
        [property: JsonPropertyName("bbox")] BoundingBox? Box);
    internal sealed record BoundingBox([property: JsonPropertyName("l")] double Left,
        [property: JsonPropertyName("b")] double Bottom, [property: JsonPropertyName("r")] double Right,
        [property: JsonPropertyName("t")] double Top, [property: JsonPropertyName("coord_origin")] string? Origin);
}
