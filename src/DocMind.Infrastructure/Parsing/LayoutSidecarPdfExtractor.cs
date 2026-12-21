using System.Buffers;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Parsing;

public sealed class LayoutSidecarPdfExtractor(IHttpClientFactory clients, IOptions<IngestionOptions> options)
    : ILayoutPdfExtractor
{
    private const int MaxResponseBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<ParsedSegment>> ExtractAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        var endpoint = options.Value.PdfLayoutSidecarUrl;
        if (endpoint is null || !endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Ingestion:PdfLayoutSidecarUrl must be a Docling HTTP conversion endpoint.");

        using var client = clients.CreateClient(nameof(LayoutSidecarPdfExtractor));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var pdf = new StreamContent(content);
            pdf.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            using var body = new MultipartFormDataContent
            {
                { pdf, "files", "input.pdf" },
                { new StringContent("json"), "to_formats" },
                { new StringContent("placeholder"), "image_export_mode" }
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = body };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = await ReadBoundedAsync(stream, deadline.Token);
            var result = await JsonSerializer.DeserializeAsync<ConversionResult>(buffer, JsonOptions, deadline.Token);
            if (result?.Status is not ("success" or "partial_success") || result.Document?.JsonContent is not { } layout)
                throw new InvalidDataException("PDF layout sidecar did not return a converted document.");

            var segments = new List<ParsedSegment>();
            foreach (var item in layout.Texts ?? [])
            {
                deadline.Token.ThrowIfCancellationRequested();
                var text = TextNormalizer.Normalize(item.Text ?? string.Empty);
                if (string.IsNullOrWhiteSpace(text)) continue;
                var provenance = item.Prov?.FirstOrDefault();
                var page = provenance?.Page;
                var bbox = provenance?.Box;
                segments.Add(new ParsedSegment(text, page, page is int number ? $"Page {number}" : null,
                    SourceMeta: new DocumentSourceMeta(Page: page, Bbox: bbox is null ? null : [bbox.Left, bbox.Bottom, bbox.Right, bbox.Top])));
            }
            return segments;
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
    private sealed record Layout(LayoutText[]? Texts);
    private sealed record LayoutText(string? Text, Provenance[]? Prov);
    private sealed record Provenance([property: JsonPropertyName("page_no")] int Page,
        [property: JsonPropertyName("bbox")] BoundingBox? Box);
    private sealed record BoundingBox([property: JsonPropertyName("l")] double Left,
        [property: JsonPropertyName("b")] double Bottom, [property: JsonPropertyName("r")] double Right,
        [property: JsonPropertyName("t")] double Top);
}
