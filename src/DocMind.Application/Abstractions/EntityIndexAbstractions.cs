using DocMind.Domain.Entities;

namespace DocMind.Application.Abstractions;

public sealed record EntityLookupQuery(
    string? Key = null,
    DocumentEntityType? EntityType = null,
    Guid? NotebookId = null,
    IReadOnlyList<Guid>? DocumentIds = null,
    IReadOnlyList<Guid>? SelectedNodeIds = null,
    int Limit = 50);

public sealed record EntityLookupHit(
    Guid LinkId,
    Guid DocumentId,
    int DocumentVersion,
    string FileName,
    Guid ChunkId,
    Guid? NodeId,
    DocumentEntityType EntityType,
    string NormalizedKey,
    string DisplayValue,
    string? VendorHint,
    int? PageNumber,
    string? SectionPath);

public interface IEntityIndexStore
{
    Task<IReadOnlyList<EntityLookupHit>> LookupEntitiesAsync(
        EntityLookupQuery query,
        CancellationToken ct = default);
}
