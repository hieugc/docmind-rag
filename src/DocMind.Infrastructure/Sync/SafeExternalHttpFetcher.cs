using System.Net;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;

namespace DocMind.Infrastructure.Sync;

public sealed class SystemDnsHostResolver : IDnsHostResolver
{
    public Task<IPAddress[]> ResolveAddressesAsync(string host, CancellationToken ct = default)
        => Dns.GetHostAddressesAsync(host, ct);
}

public sealed class SafeExternalHttpFetcher(
    IHttpClientFactory httpClientFactory,
    IDnsHostResolver dnsResolver) : IExternalUrlFetcher
{
    public async Task<ExternalFetchResult> FetchAsync(
        Uri url,
        string? allowedHost = null,
        int maxRedirects = 5,
        long maxBytes = 5 * 1024 * 1024,
        CancellationToken ct = default)
    {
        var current = await ExternalUrlGuard.ValidateAndResolveAsync(url, dnsResolver, allowedHost, ct);
        var client = httpClientFactory.CreateClient("ExternalSync");
        var redirectLimit = Math.Clamp(maxRedirects, 0, 10);

        for (var hop = 0; hop <= redirectLimit; hop++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.UserAgent.ParseAdd("DocMindRagSync/1.0");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            var status = (int)resp.StatusCode;

            if (status is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } location)
            {
                if (hop == redirectLimit)
                    throw new SsrfBlockedException($"Redirect limit ({redirectLimit}) exceeded.");
                var nextUri = location.IsAbsoluteUri ? location : new Uri(current, location);
                // Re-validate DNS and IP on EVERY redirect hop before connecting.
                current = await ExternalUrlGuard.ValidateAndResolveAsync(nextUri, dnsResolver, allowedHost, ct);
                continue;
            }

            if (resp.Content.Headers.ContentLength is long cl && cl > maxBytes)
                throw new InvalidDataException($"External response exceeds maximum allowed size ({maxBytes} bytes).");

            var body = await ReadBoundedBytesAsync(resp.Content, maxBytes, timeoutCts.Token);
            var contentType = resp.Content.Headers.ContentType?.MediaType ?? "text/plain";
            return new ExternalFetchResult(status, current.ToString(), contentType, body);
        }

        throw new SsrfBlockedException("Redirect limit exceeded.");
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"External response exceeds maximum allowed size ({maxBytes} bytes).");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
