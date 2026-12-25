using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;

namespace DocMind.Application.Services;

public sealed record PdfRouteSummary(Dictionary<string, int> Routes, int[] ReviewPages);

// The database fences publication. A worker only writes objects in its own attempt.
// Checkpoint data is internal, never part of a downloadable asset manifest.
public sealed class PdfCheckpoints(IngestionJob job, IngestionLease lease, IDurableIngestionStore store, IObjectStorage objects)
{
    private const int MaxCheckpointBytes = 32 * 1024 * 1024;
    private sealed record Pointer(Guid Attempt, string Digest, string Route, bool Review, bool Ocr, PdfLayoutStats? Stats = null);
    private sealed record Manifest(string Fingerprint, int Total, Dictionary<int, Pointer> Pages);
    private sealed record Asset(string Name, string Mime, string Hash, int Size);
    private sealed record Snapshot(ParsedSegment[] Segments, Asset[] Assets);
    private readonly SemaphoreSlim writer = new(1);
    private readonly ConcurrentDictionary<int, List<Asset>> assets = new();
    private Manifest state = new("", 0, []);
    private string Root => DocumentObjectKeys.Prefix(job.TenantId, job.DocumentId);
    private string Key(Guid attempt, int page) => Root + FormattableString.Invariant($"checkpoints/{attempt:N}/{page}.json");
    private string Images(Guid attempt, int page) => DocumentObjectKeys.Figures(job.TenantId, job.DocumentId, attempt)
        + FormattableString.Invariant($"page-{page}/");
    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    public async Task StartAsync(int total, object pipeline, CancellationToken ct)
    {
        var fingerprint = Hash(JsonSerializer.SerializeToUtf8Bytes(new { Schema = 1, job.ContentHash, pipeline }));
        state = new(fingerprint, total, []);
        if (job.CheckpointJson is { } json)
        {
            try
            {
                if (JsonSerializer.Deserialize<Manifest>(json) is { Pages: not null } saved &&
                    saved.Fingerprint == fingerprint && saved.Total == total &&
                    saved.Pages.All(p => p.Key > 0 && p.Key <= total && p.Value is { Route: not null }))
                    state = saved;
            }
            catch (JsonException) { /* Unknown format. Recompute from the checked original. */ }
        }
        await PublishAsync(ct);
    }

    // One producer per page. Capture checksums while the bytes are already in memory.
    public void TrackAsset(int page, string name, string mime, byte[] data)
        => assets.GetOrAdd(page, _ => []).Add(new(name, mime, Hash(data), data.Length));

    public Task SaveAsync(int page, string route, IReadOnlyList<ParsedSegment> segments, CancellationToken ct)
        => SaveAsync(page, route, segments, ct, stats: null);

    public async Task SaveAsync(int page, string route, IReadOnlyList<ParsedSegment> segments, CancellationToken ct, PdfLayoutStats? stats)
    {
        assets.TryRemove(page, out var files);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Snapshot(segments.ToArray(), files?.ToArray() ?? []));
        if (bytes.Length > MaxCheckpointBytes) throw new InvalidDataException("PDF checkpoint exceeds size limit.");
        var digest = Hash(bytes);
        using var content = new MemoryStream(bytes, writable: false);
        await objects.PutAsync(Key(lease.LeaseId, page), content, "application/json", digest, ct);
        var pointer = new Pointer(lease.LeaseId, digest, route, segments.Count == 0 || segments.Any(s => s.NeedsReview),
            files?.Any(f => f.Name == "manifest.json") == true || segments.Any(s => s.IsOcr), stats);
        await writer.WaitAsync(ct);
        try
        {
            state.Pages[page] = pointer;
            await PublishAsync(ct);
        }
        finally { writer.Release(); }
    }

    public async Task<ParsedSegment[]?> RestoreAsync(int page, int maxOcrPages, CancellationToken ct)
    {
        Pointer? pointer;
        await writer.WaitAsync(ct);
        try { state.Pages.TryGetValue(page, out pointer); }
        finally { writer.Release(); }
        if (pointer is null) return null;

        var data = await ReadCheckedAsync(Key(pointer.Attempt, page), pointer.Digest, MaxCheckpointBytes, ct);
        if (data is null) return null;
        var saved = JsonSerializer.Deserialize<Snapshot>(data);
        if (saved is null || saved.Segments.Any(s => s.PageNumber != page)) return null;
        var copies = new List<(Asset Asset, byte[] Data)>();
        foreach (var asset in saved.Assets)
        {
            var bytes = await ReadCheckedAsync(Images(pointer.Attempt, page) + asset.Name, asset.Hash, asset.Size, ct);
            if (bytes is null) return null;
            copies.Add((asset, bytes));
        }
        if (pointer.Ocr)
        {
            using var current = OcrIngestionScope.BeginPage(page);
            OcrIngestionScope.CheckFileAllowance(maxOcrPages);
        }
        foreach (var (asset, bytes) in copies)
        {
            using var image = new MemoryStream(bytes, writable: false);
            await objects.PutAsync(Images(lease.LeaseId, page) + asset.Name, image, asset.Mime, asset.Hash, ct);
        }
        return saved.Segments;
    }

    private async Task<byte[]?> ReadCheckedAsync(string key, string hash, int limit, CancellationToken ct)
    {
        await using var read = await objects.OpenReadAsync(key, ct: ct);
        if (read is null || read.Length < 0 || read.Length > limit) return null;
        var data = new byte[(int)read.Length];
        try { await read.Stream.ReadExactlyAsync(data, ct); }
        catch (EndOfStreamException) { return null; }
        return Hash(data) == hash ? data : null;
    }

    private async Task PublishAsync(CancellationToken ct)
    {
        var summary = new PdfRouteSummary(
            state.Pages.Values.GroupBy(p => p.Route).ToDictionary(g => g.Key, g => g.Count()),
            state.Pages.Where(p => p.Value.Review).Select(p => p.Key).Order().ToArray());
        var stats = state.Pages.Values.Select(p => p.Stats).Where(s => s is not null).ToArray();
        string? layoutStatsJson = stats.Length > 0
            ? JsonSerializer.Serialize(new PdfLayoutStats(
                stats.Sum(s => s!.TotalRegionsDetected),
                stats.Sum(s => s!.DiscardedNoiseRegions),
                stats.Sum(s => s!.OcrRegionsProcessed),
                stats.Sum(s => s!.OcrCacheHits),
                stats.Sum(s => s!.DuplicateSegments)))
            : null;
        var progress = new PageProgress(state.Pages.Count, state.Total, JsonSerializer.Serialize(summary), layoutStatsJson);
        if (!await store.SaveProgressAsync(lease, progress, JsonSerializer.Serialize(state), ct))
            throw new DocumentVersionConflictException("The ingestion lease expired.");
    }

    internal async Task CleanupAsync(bool published, CancellationToken ct)
    {
        if (state.Total == 0) return;
        await objects.DeletePrefixAsync(Root + "checkpoints/", ct);
        if (job.Attempts <= 1 && published) return;
        var current = DocumentObjectKeys.Figures(job.TenantId, job.DocumentId, lease.LeaseId);
        foreach (var key in await objects.ListKeysAsync(Root + "figures/", ct))
            if (!published || !key.StartsWith(current, StringComparison.Ordinal))
                await objects.DeleteAsync(key, ct);
    }
}
