using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Abstractions;

/// <summary>
/// Extended OCR service supporting explicit cache bypass for manual per-page Re-OCR.
/// </summary>
public interface ICacheableOcrService : IOcrService
{
    Task<OcrResult> ExtractMarkdownAsync(
        byte[] imageBytes,
        string mimeType,
        string contextHint,
        bool bypassCache,
        CancellationToken ct = default);
}

public interface IPageOcrService : IOcrService
{
    Task<IReadOnlyList<OcrResult>> ExtractPageAsync(
        IReadOnlyList<OcrPageImageData> images, string contextHint, bool bypassCache, CancellationToken ct = default);
}

public interface IOcrUsageStore
{
    Task<bool> TryReservePageAsync(DateOnly utcDay, int pageLimit, CancellationToken ct = default);
}

public sealed class OcrQuotaExceededException(string message, DateTimeOffset? resetAtUtc = null)
    : InvalidOperationException(message)
{
    public DateTimeOffset? ResetAtUtc { get; } = resetAtUtc;
}

/// <summary>
/// Persistence store for SHA-256 keyed OCR results.
/// </summary>
public interface IOcrCacheStore
{
    Task<OcrCacheEntry?> GetAsync(Guid tenantId, string imageHash, string provider, string model, CancellationToken ct = default);
    Task SetAsync(OcrCacheEntry entry, CancellationToken ct = default);
}

/// <summary>
/// Storage for extracted per-page images so individual pages can be re-OCR'd without keeping the full PDF.
/// </summary>
public interface IOcrPageStorage
{
    Task SavePageImagesAsync(Guid documentId, int pageNumber, IReadOnlyList<OcrPageImageData> images, CancellationToken ct = default);
    Task<IReadOnlyList<OcrPageImageData>> GetPageImagesAsync(Guid documentId, int pageNumber, CancellationToken ct = default);
    Task<IReadOnlyList<int>> ListStoredPageNumbersAsync(Guid documentId, CancellationToken ct = default);
    Task DeleteDocumentPagesAsync(Guid documentId, CancellationToken ct = default);
}

/// <summary>
/// Store capability for replacing only the chunks belonging to a single page after Re-OCR.
/// </summary>
public interface IPageChunkStore
{
    Task<IReadOnlyList<DocumentChunk>?> ReplacePageChunksAsync(
        Guid documentId,
        int pageNumber,
        IReadOnlyList<DocumentChunk> newPageChunks,
        CancellationToken ct = default,
        IReadOnlyList<DocumentNode>? proposedNodes = null);
}
