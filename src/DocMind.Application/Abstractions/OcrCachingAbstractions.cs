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
    Task<bool> TryReservePhysicalPageAsync(DateOnly utcDay, int pageLimit, int? accountTotalPageLimit, CancellationToken ct = default)
        => TryReservePageAsync(utcDay, pageLimit, ct);
    Task<bool> TryReserveOcrApiCallAsync(DateOnly utcDay, int dailyCallLimit, CancellationToken ct = default)
        => Task.FromResult(dailyCallLimit > 0);
}

public enum AiUsageCategory
{
    Ocr = 0,
    Chat = 1,
    Embedding = 2,
    Tts = 3
}

public sealed record AccountUsageSummary(
    int OcrPagesToday,
    int OcrApiCallsToday,
    long OcrInputTokensToday,
    long OcrOutputTokensToday,
    int ChatCallsToday,
    long ChatInputTokensToday,
    long ChatOutputTokensToday,
    int EmbeddingCallsToday,
    long EmbeddingTokensToday,
    int TotalOcrApiCalls,
    long TotalOcrInputTokens,
    long TotalOcrOutputTokens,
    int TotalChatCalls,
    long TotalChatInputTokens,
    long TotalChatOutputTokens,
    long TotalEmbeddingTokens,
    int TtsCallsToday = 0,
    long TtsCharactersToday = 0,
    int TotalTtsCalls = 0,
    long TotalTtsCharacters = 0);

public interface IAccountUsageStore
{
    Task RecordUsageAsync(
        Guid tenantId,
        Guid? accountId,
        DateOnly utcDay,
        AiUsageCategory category,
        long inputTokens,
        long outputTokens,
        CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, AccountUsageSummary>> GetAccountSummariesAsync(DateOnly utcDay, CancellationToken ct = default);
}

public sealed class AccountTotalOcrQuotaException(int limit)
    : InvalidOperationException($"Account OCR total limit of {limit} pages exceeded.");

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
    Task<int> InvalidatePageAsync(Guid tenantId, string cacheOwnerKey, string contentHash, int? pageNumber, CancellationToken ct = default)
        => Task.FromResult(0);
    Task<int> PruneExpiredBatchAsync(DateTimeOffset expiredBeforeUtc, int batchSize, CancellationToken ct = default)
        => Task.FromResult(0);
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
