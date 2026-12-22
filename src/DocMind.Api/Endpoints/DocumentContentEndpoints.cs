using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Ocr;
using Microsoft.Net.Http.Headers;

namespace DocMind.Api.Endpoints;

public static class DocumentContentEndpoints
{
    public static void MapDocumentContentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/documents/{id:guid}/content", StreamOriginalAsync);
        app.MapGet("/api/documents/{id:guid}/assets/{assetName}", StreamAssetAsync);
        app.MapGet("/api/documents/{id:guid}/table-preview", async (
            Guid id, string? sheet, int? firstRow, IStructuredTableStore tables, CancellationToken ct) =>
        {
            var preview = await tables.ReadSheetPreviewAsync(id, sheet, Math.Max(1, firstRow ?? 1), 100, ct);
            return preview is null ? Results.NotFound() : Results.Ok(preview);
        });
    }

    private static async Task StreamOriginalAsync(Guid id, HttpContext http, IDocumentStore store, IObjectStorage objects,
        CancellationToken ct)
    {
        var doc = await store.GetAsync(id, ct);
        if (doc?.OriginalObjectKey is not { } key || key != DocumentObjectKeys.Original(doc.TenantId, doc.Id) || await store.GetNotebookAsync(doc.NotebookId, ct) is null
            || await objects.GetInfoAsync(key, ct) is not { } info)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        ObjectRange? slice = null;
        if (http.Request.Headers.TryGetValue(HeaderNames.Range, out var range)
            && !TryGetRange(range.ToString(), info.Length, out slice))
        {
            http.Response.Headers.ContentRange = FormattableString.Invariant($"bytes */{info.Length}");
            http.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            return;
        }

        await using var read = await objects.OpenReadAsync(key, slice, ct);
        if (read is null)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(Path.GetFileName(doc.FileName.Replace('\\', '/')));
        http.Response.Headers.ContentDisposition = disposition.ToString();
        http.Response.Headers.AcceptRanges = "bytes";
        if (slice is not null)
        {
            http.Response.StatusCode = StatusCodes.Status206PartialContent;
            http.Response.Headers.ContentRange = FormattableString.Invariant($"bytes {slice.Offset}-{slice.End}/{info.Length}");
        }
        await WriteAsync(http.Response, read, MimeForOriginal(doc.FileName), ct);
    }

    private static async Task StreamAssetAsync(Guid id, string assetName, HttpContext http,
        IDocumentStore store, ObjectOcrPageStorage images, CancellationToken ct)
    {
        var doc = await store.GetAsync(id, ct);
        if (doc is null || await store.GetNotebookAsync(doc.NotebookId, ct) is null
            || await images.OpenPublishedAssetAsync(doc, assetName, ct) is not { } asset)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await using var read = asset.Read;
        await WriteAsync(http.Response, read, asset.Mime, ct);
    }

    private static async Task WriteAsync(HttpResponse response, ObjectRead read, string mime, CancellationToken ct)
    {
        response.ContentType = mime;
        response.ContentLength = read.Length;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = "private, no-store";
        await read.Stream.CopyToAsync(response.Body, ct);
    }

    private static bool TryGetRange(string header, long length, out ObjectRange? range)
    {
        range = null;
        if (length < 1 || !System.Net.Http.Headers.RangeHeaderValue.TryParse(header, out var requested)
            || !requested.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || requested.Ranges.Count != 1)
            return false;

        var item = requested.Ranges.Single();
        var start = item.From ?? Math.Max(0, length - (item.To ?? 0));
        var end = item.From.HasValue && item.To.HasValue ? Math.Min(item.To.Value, length - 1) : length - 1;
        if (start > end || start < 0) return false;
        range = new ObjectRange(start, end - start + 1);
        return true;
    }

    private static string MimeForOriginal(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".xml" => "application/xml",
        ".csv" => "text/csv",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".txt" or ".md" or ".markdown" => "text/plain",
        _ => "application/octet-stream"
    };
}
