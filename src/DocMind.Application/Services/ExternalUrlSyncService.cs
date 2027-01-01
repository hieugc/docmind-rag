using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;

namespace DocMind.Application.Services;

/// <summary>
/// Synchronizes single external URLs and XML sitemaps into tenant/notebook workspaces through the
/// durable ingestion pipeline with SSRF checks, idempotent hashing, checkpoint resume, and immediate
/// retrieval revocation on 401/403 (V4 N7).
/// </summary>
public sealed partial class ExternalUrlSyncService(
    IExternalSyncStore syncStore,
    IExternalUrlFetcher fetcher,
    IDocumentStore documentStore,
    DocumentIngestionService ingestion,
    ITenantContext tenantContext,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<SyncRunOutcome> SyncUrlAsync(
        SyncUrlRequest request,
        CancellationToken ct = default,
        int? maxLogicalDocuments = null)
    {
        if (!Uri.TryCreate(request.Url?.Trim(), UriKind.Absolute, out var uri))
            throw new SsrfBlockedException("Invalid external URL.");

        var notebookId = request.NotebookId ?? (await documentStore.EnsureDefaultNotebookAsync(ct)).Id;
        var rootUrl = NormalizeExternalUrl(uri);
        var allowedHost = uri.DnsSafeHost.Trim().TrimEnd('.');
        var existingSource = await syncStore.FindSourceAsync(notebookId, rootUrl, ct);
        var isNewSource = existingSource is null;
        var source = existingSource ?? new ExternalSyncSource
        {
            TenantId = tenantContext.TenantId,
            NotebookId = notebookId,
            Kind = ExternalSourceKind.SingleUrl,
            RootUrl = rootUrl,
            AllowedHost = allowedHost,
            SyncIntervalMinutes = Math.Clamp(request.SyncIntervalMinutes ?? 1440, 15, 43_200),
            RetentionDays = Math.Clamp(request.RetentionDays ?? 30, 1, 365)
        };
        if (request.SyncIntervalMinutes is int interval) source.SyncIntervalMinutes = Math.Clamp(interval, 15, 43_200);
        if (request.RetentionDays is int retention) source.RetentionDays = Math.Clamp(retention, 1, 365);

        // Fetch and validate SSRF before inserting a brand-new connector row so blocked URLs leave no orphan source.
        var fetch = await fetcher.FetchAsync(uri, source.AllowedHost, ct: ct);
        if (isNewSource)
            await syncStore.SaveSourceAsync(source, ct);

        var itemOutcome = await ProcessFetchedItemAsync(source, uri, rootUrl, fetch, maxLogicalDocuments, ct);
        source.Status = itemOutcome.Status;
        source.LastSyncedAtUtc = _clock.GetUtcNow();
        source.LastError = itemOutcome.Error;
        await syncStore.SaveSourceAsync(source, ct);

        return new SyncRunOutcome(
            source.Id, source.NotebookId, source.Kind, source.Status,
            source.CheckpointUrl, source.SyncIntervalMinutes, source.RetentionDays, [itemOutcome]);
    }

    public async Task<SyncRunOutcome> SyncSitemapAsync(
        SyncSitemapRequest request,
        CancellationToken ct = default,
        int? maxLogicalDocuments = null)
    {
        if (!Uri.TryCreate(request.SitemapUrl?.Trim(), UriKind.Absolute, out var sitemapUri))
            throw new SsrfBlockedException("Invalid sitemap URL.");

        var notebookId = request.NotebookId ?? (await documentStore.EnsureDefaultNotebookAsync(ct)).Id;
        var rootUrl = NormalizeExternalUrl(sitemapUri);
        var allowedHost = sitemapUri.DnsSafeHost.Trim().TrimEnd('.');
        var existingSource = await syncStore.FindSourceAsync(notebookId, rootUrl, ct);
        var isNewSource = existingSource is null;
        var source = existingSource ?? new ExternalSyncSource
        {
            TenantId = tenantContext.TenantId,
            NotebookId = notebookId,
            Kind = ExternalSourceKind.Sitemap,
            RootUrl = rootUrl,
            AllowedHost = allowedHost,
            SyncIntervalMinutes = Math.Clamp(request.SyncIntervalMinutes ?? 1440, 15, 43_200),
            RetentionDays = Math.Clamp(request.RetentionDays ?? 30, 1, 365)
        };
        if (request.ResetCheckpoint)
            source.CheckpointUrl = null;
        if (request.SyncIntervalMinutes is int interval) source.SyncIntervalMinutes = Math.Clamp(interval, 15, 43_200);
        if (request.RetentionDays is int retention) source.RetentionDays = Math.Clamp(retention, 1, 365);

        // Fetch and validate SSRF before creating a new connector row.
        var sitemapFetch = await fetcher.FetchAsync(sitemapUri, allowedHost, ct: ct);

        if (sitemapFetch.StatusCode is 401 or 403)
        {
            source.Status = ExternalSourceStatus.AccessRevoked;
            source.LastError = $"HTTP {sitemapFetch.StatusCode}";
            source.LastSyncedAtUtc = _clock.GetUtcNow();
            await syncStore.SaveSourceAsync(source, ct);
            await RevokeAllSourceItemsAsync(source.Id, ct);
            return new SyncRunOutcome(source.Id, source.NotebookId, source.Kind, source.Status,
                source.CheckpointUrl, source.SyncIntervalMinutes, source.RetentionDays, []);
        }
        if (sitemapFetch.StatusCode is 404 or 410)
        {
            source.Status = ExternalSourceStatus.Removed;
            source.LastError = $"HTTP {sitemapFetch.StatusCode}";
            source.LastSyncedAtUtc = _clock.GetUtcNow();
            await syncStore.SaveSourceAsync(source, ct);
            return new SyncRunOutcome(source.Id, source.NotebookId, source.Kind, source.Status,
                source.CheckpointUrl, source.SyncIntervalMinutes, source.RetentionDays, []);
        }
        if (sitemapFetch.StatusCode is < 200 or >= 300)
        {
            source.Status = ExternalSourceStatus.Failed;
            source.LastError = $"Sitemap HTTP {sitemapFetch.StatusCode}";
            await syncStore.SaveSourceAsync(source, ct);
            return new SyncRunOutcome(source.Id, source.NotebookId, source.Kind, source.Status,
                source.CheckpointUrl, source.SyncIntervalMinutes, source.RetentionDays, []);
        }

        List<Uri> urls;
        try
        {
            urls = ParseSitemapUrls(sitemapFetch.BodyBytes, allowedHost);
        }
        catch (InvalidDataException ex)
        {
            // Never reconcile or dismiss existing workspace docs when the upstream returns HTML, malformed XML, or an unsupported sitemap index.
            if (!isNewSource)
            {
                source.Status = ExternalSourceStatus.Failed;
                source.LastError = ex.Message;
                await syncStore.SaveSourceAsync(source, ct);
            }
            throw;
        }

        await syncStore.SaveSourceAsync(source, ct);

        var maxItems = Math.Clamp(request.MaxItems, 1, 100);
        var startIndex = 0;
        if (!string.IsNullOrWhiteSpace(source.CheckpointUrl))
        {
            var cpIdx = urls.FindIndex(u => string.Equals(NormalizeExternalUrl(u), source.CheckpointUrl, StringComparison.Ordinal));
            if (cpIdx >= 0 && cpIdx + 1 < urls.Count)
                startIndex = cpIdx + 1;
        }

        var outcomes = new List<SyncItemOutcome>();
        var completedCrawl = false;
        var processedThisRun = 0;
        var quotaStopped = false;

        for (var i = startIndex; i < urls.Count; i++)
        {
            if (ct.IsCancellationRequested || processedThisRun >= maxItems)
                break;

            var targetUri = urls[i];
            var normalizedTarget = NormalizeExternalUrl(targetUri);
            try
            {
                var fetch = await fetcher.FetchAsync(targetUri, source.AllowedHost, ct: ct);
                var itemOutcome = await ProcessFetchedItemAsync(source, targetUri, normalizedTarget, fetch, maxLogicalDocuments, ct);
                outcomes.Add(itemOutcome);
                processedThisRun++;
                source.CheckpointUrl = normalizedTarget;
                source.Status = i + 1 < urls.Count ? ExternalSourceStatus.Partial : ExternalSourceStatus.Active;
                source.LastSyncedAtUtc = _clock.GetUtcNow();
                source.LastError = null;
                await syncStore.SaveSourceAsync(source, ct);

                if (i + 1 == urls.Count)
                    completedCrawl = true;
            }
            catch (LogicalDocumentQuotaException ex)
            {
                // Stop crawl without marking completedCrawl so existing synced pages are never dismissed when quota blocks mid-crawl.
                outcomes.Add(new SyncItemOutcome(normalizedTarget, ExternalSourceStatus.Failed, null, 0, false, ex.Message));
                source.Status = ExternalSourceStatus.Partial;
                source.LastError = ex.Message;
                source.LastSyncedAtUtc = _clock.GetUtcNow();
                await syncStore.SaveSourceAsync(source, ct);
                quotaStopped = true;
                break;
            }
        }

        if (urls.Count == 0 && !quotaStopped)
            completedCrawl = true;

        // NEVER infer deletion from a partial, interrupted, invalid, or quota-stopped crawl.
        if (completedCrawl && !quotaStopped)
        {
            source.CheckpointUrl = null;
            source.Status = ExternalSourceStatus.Active;
            source.LastSyncedAtUtc = _clock.GetUtcNow();
            source.LastError = null;
            await syncStore.SaveSourceAsync(source, ct);

            var currentUrlSet = urls.Select(NormalizeExternalUrl).ToHashSet(StringComparer.Ordinal);
            var existingItems = await syncStore.ListItemsBySourceAsync(source.Id, ct);
            foreach (var existing in existingItems)
            {
                if (!currentUrlSet.Contains(existing.ExternalUrl) && existing.Status == ExternalSourceStatus.Active)
                {
                    existing.Status = ExternalSourceStatus.Removed;
                    existing.LastSyncedAtUtc = _clock.GetUtcNow();
                    if (existing.DocumentId is Guid docId)
                        await documentStore.DismissFromWorkspaceAsync(docId, ct);
                    await syncStore.SaveItemAsync(existing, ct);
                }
            }
        }

        return new SyncRunOutcome(
            source.Id, source.NotebookId, source.Kind, source.Status,
            source.CheckpointUrl, source.SyncIntervalMinutes, source.RetentionDays, outcomes);
    }

    private async Task<SyncItemOutcome> ProcessFetchedItemAsync(
        ExternalSyncSource source,
        Uri uri,
        string urlString,
        ExternalFetchResult fetch,
        int? maxLogicalDocuments,
        CancellationToken ct)
    {
        var item = await syncStore.FindItemAsync(source.Id, urlString, ct) ?? new ExternalSyncItem
        {
            TenantId = source.TenantId,
            NotebookId = source.NotebookId,
            SourceId = source.Id,
            ExternalUrl = urlString
        };

        if (fetch.StatusCode is 401 or 403)
        {
            item.Status = ExternalSourceStatus.AccessRevoked;
            item.LastError = $"HTTP {fetch.StatusCode}";
            item.LastSyncedAtUtc = _clock.GetUtcNow();
            if (item.DocumentId is Guid revokedDocId)
                await documentStore.DismissFromWorkspaceAsync(revokedDocId, ct);
            await syncStore.SaveItemAsync(item, ct);
            return new SyncItemOutcome(urlString, ExternalSourceStatus.AccessRevoked, item.DocumentId, item.ContentVersion, false, item.LastError);
        }

        if (fetch.StatusCode is 404 or 410)
        {
            item.Status = ExternalSourceStatus.Removed;
            item.LastError = $"HTTP {fetch.StatusCode}";
            item.LastSyncedAtUtc = _clock.GetUtcNow();
            if (item.DocumentId is Guid removedDocId)
                await documentStore.DismissFromWorkspaceAsync(removedDocId, ct);
            await syncStore.SaveItemAsync(item, ct);
            return new SyncItemOutcome(urlString, ExternalSourceStatus.Removed, item.DocumentId, item.ContentVersion, false, item.LastError);
        }

        if (fetch.StatusCode is < 200 or >= 300)
        {
            item.Status = ExternalSourceStatus.Failed;
            item.LastError = $"HTTP {fetch.StatusCode}";
            item.LastSyncedAtUtc = _clock.GetUtcNow();
            await syncStore.SaveItemAsync(item, ct);
            return new SyncItemOutcome(urlString, ExternalSourceStatus.Failed, item.DocumentId, item.ContentVersion, false, item.LastError);
        }

        var markdown = NormalizeToMarkdown(fetch.FinalUrl, fetch.ContentType, fetch.BodyBytes);
        var markdownBytes = Encoding.UTF8.GetBytes(markdown);
        var hash = Convert.ToHexStringLower(SHA256.HashData(markdownBytes));

        if (string.Equals(item.ContentHash, hash, StringComparison.OrdinalIgnoreCase)
            && item.Status == ExternalSourceStatus.Active
            && item.DocumentId is Guid activeDocId
            && await documentStore.GetAsync(activeDocId, ct) is { IsActive: true, DeletedFromWorkspaceAtUtc: null })
        {
            item.LastSyncedAtUtc = _clock.GetUtcNow();
            item.LastError = null;
            await syncStore.SaveItemAsync(item, ct);
            return new SyncItemOutcome(urlString, ExternalSourceStatus.Active, activeDocId, item.ContentVersion, Deduplicated: true);
        }

        var fileName = BuildStableFileName(uri, urlString);
        var logicalDocKey = BuildExternalLogicalKey(source.Id, urlString);
        await using var stream = new MemoryStream(markdownBytes);
        var ingested = await ingestion.IngestAsync(
            stream, fileName, "text/markdown", markdownBytes.Length, source.NotebookId, ct,
            maxLogicalDocuments: maxLogicalDocuments,
            logicalDocKeyOverride: logicalDocKey);
        item.ContentHash = hash;
        item.DocumentId = ingested.Document.Id;
        item.ContentVersion = ingested.Deduplicated ? Math.Max(1, item.ContentVersion) : item.ContentVersion + 1;
        item.Status = ExternalSourceStatus.Active;
        item.LastSyncedAtUtc = _clock.GetUtcNow();
        item.LastError = null;
        await syncStore.SaveItemAsync(item, ct);
        return new SyncItemOutcome(urlString, ExternalSourceStatus.Active, ingested.Document.Id, item.ContentVersion, ingested.Deduplicated);
    }

    private async Task RevokeAllSourceItemsAsync(Guid sourceId, CancellationToken ct)
    {
        var items = await syncStore.ListItemsBySourceAsync(sourceId, ct);
        foreach (var item in items)
        {
            item.Status = ExternalSourceStatus.AccessRevoked;
            item.LastSyncedAtUtc = _clock.GetUtcNow();
            if (item.DocumentId is Guid docId)
                await documentStore.DismissFromWorkspaceAsync(docId, ct);
            await syncStore.SaveItemAsync(item, ct);
        }
    }

    private static List<Uri> ParseSitemapUrls(byte[] xmlBytes, string allowedHost)
    {
        var xml = Encoding.UTF8.GetString(xmlBytes);
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"Invalid sitemap XML: {ex.Message}", ex);
        }

        var rootName = doc.Root?.Name.LocalName;
        if (string.Equals(rootName, "sitemapindex", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unsupported sitemap format: <sitemapindex> is not supported; supply a <urlset> sitemap URL.");

        if (!string.Equals(rootName, "urlset", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Invalid sitemap root element '<{rootName ?? "none"}>': expected <urlset>.");

        var list = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var urlEl in doc.Root!.Elements().Where(e => e.Name.LocalName.Equals("url", StringComparison.OrdinalIgnoreCase)))
        {
            var loc = urlEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("loc", StringComparison.OrdinalIgnoreCase));
            if (loc is null) continue;
            var raw = loc.Value.Trim();
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) continue;
            if (!uri.DnsSafeHost.Trim().TrimEnd('.').Equals(allowedHost, StringComparison.OrdinalIgnoreCase)) continue;
            var normalized = NormalizeExternalUrl(uri);
            if (seen.Add(normalized))
                list.Add(uri);
        }
        return list;
    }

    private static string NormalizeToMarkdown(string finalUrl, string contentType, byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        if (contentType.Contains("html", StringComparison.OrdinalIgnoreCase) || text.Contains("<html", StringComparison.OrdinalIgnoreCase))
        {
            text = ScriptStyleRegex().Replace(text, " ");
            text = BlockTagRegex().Replace(text, "\n\n");
            text = HtmlTagRegex().Replace(text, " ");
            text = System.Net.WebUtility.HtmlDecode(text);
        }
        var normalized = TextNormalizer.Normalize(text);
        return $"# External Source: {finalUrl}\n\n{normalized}\n";
    }

    private static string NormalizeExternalUrl(Uri uri)
    {
        var builder = new UriBuilder(uri)
        {
            Host = uri.DnsSafeHost.Trim().TrimEnd('.').ToLowerInvariant(),
            Fragment = string.Empty
        };
        if ((builder.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && builder.Port == 80)
            || (builder.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) && builder.Port == 443))
        {
            builder.Port = -1;
        }
        return builder.Uri.AbsoluteUri;
    }

    private static string BuildExternalLogicalKey(Guid sourceId, string normalizedUrl)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl)));
        return $"ext:{sourceId:N}:{hash[..24]}";
    }

    private static string BuildStableFileName(Uri uri, string normalizedUrl)
    {
        var raw = $"{uri.Host}{uri.AbsolutePath}";
        var slug = SafeFileCharsRegex().Replace(raw, "_").Trim('_');
        var needsDisambiguator = !string.IsNullOrEmpty(uri.Query) || slug.Length > 100;
        if (slug.Length > 100) slug = slug[..100].TrimEnd('_');
        if (string.IsNullOrWhiteSpace(slug)) slug = "external_page";
        if (!needsDisambiguator)
            return $"{slug}.md";

        var suffix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl)))[..8];
        return $"{slug}_{suffix}.md";
    }

    [GeneratedRegex(@"<(?:script|style)\b[^>]*>[\s\S]*?</(?:script|style)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex(@"</?(?:p|div|h[1-6]|li|tr|br|section|article)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BlockTagRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"[^A-Za-z0-9._\-]+", RegexOptions.CultureInvariant)]
    private static partial Regex SafeFileCharsRegex();
}
