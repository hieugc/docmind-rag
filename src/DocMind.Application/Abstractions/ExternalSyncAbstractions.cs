using System.Net;
using DocMind.Domain.Entities;

namespace DocMind.Application.Abstractions;

public sealed class SsrfBlockedException(string message) : InvalidOperationException(message);

public sealed record ExternalFetchResult(
    int StatusCode,
    string FinalUrl,
    string ContentType,
    byte[] BodyBytes);

public interface IDnsHostResolver
{
    Task<IPAddress[]> ResolveAddressesAsync(string host, CancellationToken ct = default);
}

public interface IExternalUrlFetcher
{
    Task<ExternalFetchResult> FetchAsync(
        Uri url,
        string? allowedHost = null,
        int maxRedirects = 5,
        long maxBytes = 5 * 1024 * 1024,
        CancellationToken ct = default);
}

public interface IExternalSyncStore
{
    Task<ExternalSyncSource?> FindSourceAsync(Guid notebookId, string rootUrl, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalSyncSource>> ListSourcesAsync(Guid? notebookId = null, CancellationToken ct = default);
    Task SaveSourceAsync(ExternalSyncSource source, CancellationToken ct = default);
    Task<ExternalSyncItem?> FindItemAsync(Guid sourceId, string externalUrl, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalSyncItem>> ListItemsBySourceAsync(Guid sourceId, CancellationToken ct = default);
    Task SaveItemAsync(ExternalSyncItem item, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalSyncSource>> ListDueSourcesForSchedulerAsync(DateTimeOffset nowUtc, int maxBatch = 20, CancellationToken ct = default);
    Task<int> PruneExpiredSyncItemsAsync(DateTimeOffset nowUtc, int maxBatch = 50, CancellationToken ct = default);
}

public sealed record SyncUrlRequest(
    string Url,
    Guid? NotebookId = null,
    int? SyncIntervalMinutes = null,
    int? RetentionDays = null);

public sealed record SyncSitemapRequest(
    string SitemapUrl,
    Guid? NotebookId = null,
    int MaxItems = 25,
    bool ResetCheckpoint = false,
    int? SyncIntervalMinutes = null,
    int? RetentionDays = null);

public sealed record SyncItemOutcome(
    string Url,
    ExternalSourceStatus Status,
    Guid? DocumentId,
    int ContentVersion,
    bool Deduplicated,
    string? Error = null);

public sealed record SyncRunOutcome(
    Guid SourceId,
    Guid NotebookId,
    ExternalSourceKind Kind,
    ExternalSourceStatus Status,
    string? CheckpointUrl,
    int SyncIntervalMinutes,
    int RetentionDays,
    IReadOnlyList<SyncItemOutcome> Items);
