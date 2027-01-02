using DocMind.Api.Security;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Api.Endpoints;

public static class DocumentTreeEndpoints
{
    public static void MapDocumentTreeEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/documents/{id:guid}/tree", async (Guid id, IDocumentTreeStore store, CancellationToken ct) =>
        {
            var snapshot = await store.GetTreeAsync(id, ct);
            if (snapshot is null) return Results.NotFound();
            return Results.Ok(ToResponse(snapshot));
        });

        routes.MapPost("/api/documents/{id:guid}/rebuild-tree", async (
            Guid id, HttpRequest request, IDocumentTreeStore store, DocumentIngestionService ingestion,
            IObjectStorage objects, IQuotaService quota, IOptions<IngestionOptions> options, ITenantContext tenantCtx, CancellationToken ct) =>
        {
            var snapshot = await store.GetTreeAsync(id, ct);
            if (snapshot is null) return Results.NotFound();
            if (!tenantCtx.IsAdmin && (snapshot.Document.Visibility == DocumentVisibility.TenantShared
                || snapshot.Document.OwnerUserId != tenantCtx.GetOwnerUserId()))
                return Results.Forbid();
            if (snapshot.Document.Status != DocumentStatus.Indexed)
                return Results.Conflict(new { code = "document_not_indexed" });

            var allowed = await quota.TryConsumeRequestAsync(ct);
            if (!allowed.Allowed) return EndpointHelpers.MapQuotaFailure(allowed);

            if (request.HasFormContentType)
            {
                var form = await request.ReadFormAsync(ct);
                var original = form.Files.GetFile("file");
                if (original is null || original.Length > options.Value.MaxFileSizeBytes)
                    return Results.BadRequest(new { error = "Supply the original document within the upload size limit." });

                var (valid, error) = await UploadValidator.ValidateAsync(original, ct);
                if (!valid) return Results.BadRequest(new { error });

                await using var stream = original.OpenReadStream();
                snapshot = await ingestion.BuildReconstructedTreeAsync(snapshot, stream, ct);
                if (snapshot is null)
                    return Results.Conflict(new { code = "original_hash_mismatch", error = "The uploaded file differs from the indexed original." });
            }
            else if (snapshot.Document.OriginalObjectKey is { } key)
            {
                await using var original = await objects.OpenReadAsync(key, ct: ct);
                if (original is not null)
                {
                    snapshot = await ingestion.BuildReconstructedTreeAsync(snapshot, original.Stream, ct);
                    if (snapshot is null)
                        return Results.Conflict(new { code = "original_hash_mismatch", error = "The stored file differs from the indexed original." });
                }
                else if (snapshot.Nodes.Count == 0)
                {
                    return Results.Conflict(new { code = "original_required", error = "Supply the original document to rebuild its tree." });
                }
            }
            else if (snapshot.Nodes.Count == 0)
            {
                return Results.Conflict(new { code = "original_required", error = "Supply the original document to rebuild its tree." });
            }

            snapshot = snapshot with
            {
                Nodes = snapshot.Nodes.Select(node => node with { SummaryText = null, SummaryEmbedding = null }).ToArray()
            };
            if (!await store.ReplaceTreeAsync(snapshot, ct))
                return Results.Conflict(new { code = "document_changed", error = "The document changed while its tree was being rebuilt." });

            return Results.Accepted($"/api/documents/{id:D}/tree", new { documentId = id, summaryPending = true });
        }).DisableAntiforgery().RequireRateLimiting("rag-api");

        routes.MapGet("/api/documents/{id:guid}/pages/{pageNumber:int}/images/{index:int}", async (
            Guid id, int pageNumber, int index, HttpResponse response, IDocumentStore store,
            IOcrPageStorage storage, CancellationToken ct) =>
        {
            if (pageNumber < 1 || index < 1
                || await store.GetAsync(id, ct) is not { Status: DocumentStatus.Indexed } document
                || await store.GetNotebookAsync(document.NotebookId, ct) is null)
            {
                return Results.NotFound();
            }

            var images = await storage.GetPageImagesAsync(id, pageNumber, ct);
            var image = images.FirstOrDefault(image => image.SourceMeta?.FigureIndex == index);
            if (image is null) return Results.NotFound();

            EndpointHelpers.SetPrivateContentHeaders(response);
            return Results.File(image.Bytes, image.MimeType);
        });

        routes.MapGet("/api/entities/lookup", async (
            string? key,
            string? type,
            Guid? notebookId,
            Guid[]? documentIds,
            Guid[]? selectedNodeIds,
            int? limit,
            IEntityIndexStore entityStore,
            CancellationToken ct) =>
        {
            DocumentEntityType? parsedType = null;
            if (!string.IsNullOrWhiteSpace(type))
            {
                if (!Enum.TryParse<DocumentEntityType>(type, ignoreCase: true, out var t))
                    return Results.BadRequest(new { error = "Invalid entity type. Use Sku, Vendor, or Contract." });
                parsedType = t;
            }

            var hits = await entityStore.LookupEntitiesAsync(
                new EntityLookupQuery(key, parsedType, notebookId, documentIds, selectedNodeIds, limit ?? 50),
                ct);
            return Results.Ok(hits);
        });
    }

    private static object ToResponse(DocumentTreeSnapshot snapshot)
    {
        var synthetic = snapshot.Nodes.Count == 0;
        var nodes = synthetic ? [DocumentTreeBuilder.CreateRoot(snapshot.Document)] : snapshot.Nodes;
        return new
        {
            documentId = snapshot.Document.Id,
            synthetic,
            snapshot.Document.SummaryPending,
            nodes = nodes.Select(node => new
            {
                node.Id,
                node.ParentId,
                node.Path,
                nodeType = node.NodeType.ToString(),
                node.Title,
                node.Depth,
                node.OrderIndex,
                node.SummaryText,
                sourceMeta = DocumentSourceMeta.Deserialize(node.SourceMetaJson)
            })
        };
    }
}
