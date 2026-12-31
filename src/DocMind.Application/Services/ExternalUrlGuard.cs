using System.Net;
using System.Net.Sockets;
using DocMind.Application.Abstractions;

namespace DocMind.Application.Services;

/// <summary>
/// Validates external URLs and every redirect hop against private, loopback, link-local,
/// cloud-metadata, and non-public IP ranges to prevent SSRF (V4 N7).
/// </summary>
public static class ExternalUrlGuard
{
    public static async Task<Uri> ValidateAndResolveAsync(
        Uri uri,
        IDnsHostResolver dnsResolver,
        string? allowedHost = null,
        CancellationToken ct = default)
    {
        if (!uri.IsAbsoluteUri)
            throw new SsrfBlockedException("External URL must be absolute.");
        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            throw new SsrfBlockedException("Only http and https URLs are permitted.");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new SsrfBlockedException("Embedded URL credentials are not permitted.");

        var host = uri.DnsSafeHost.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(host))
            throw new SsrfBlockedException("URL host is required.");

        if (!string.IsNullOrWhiteSpace(allowedHost)
            && !host.Equals(allowedHost, StringComparison.OrdinalIgnoreCase))
            throw new SsrfBlockedException($"Host '{host}' is outside the allowed sync domain '{allowedHost}'.");

        if (IsForbiddenHostName(host))
            throw new SsrfBlockedException($"Host '{host}' is blocked by SSRF policy.");

        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsBlockedIpAddress(literalIp))
                throw new SsrfBlockedException($"IP address '{literalIp}' is blocked by SSRF policy.");
            return uri;
        }

        IPAddress[] resolved;
        try
        {
            resolved = await dnsResolver.ResolveAddressesAsync(host, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new SsrfBlockedException($"Could not resolve host '{host}'.");
        }

        if (resolved.Length == 0)
            throw new SsrfBlockedException($"Host '{host}' did not resolve to any IP address.");

        foreach (var ip in resolved)
        {
            if (IsBlockedIpAddress(ip))
                throw new SsrfBlockedException($"Resolved IP '{ip}' for host '{host}' is blocked by SSRF policy.");
        }

        return uri;
    }

    public static bool IsForbiddenHostName(string host)
    {
        var lower = host.Trim().TrimEnd('.').ToLowerInvariant();
        return lower == "localhost"
            || lower.EndsWith(".localhost", StringComparison.Ordinal)
            || lower.EndsWith(".local", StringComparison.Ordinal)
            || lower.EndsWith(".internal", StringComparison.Ordinal)
            || lower == "metadata.google.internal"
            || lower == "metadata";
    }

    public static bool IsBlockedIpAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast) || address.Equals(IPAddress.None))
            return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 0                                      // 0.0.0.0/8
                || b[0] == 10                                     // 10.0.0.0/8 RFC1918
                || b[0] == 127                                    // 127.0.0.0/8 Loopback
                || (b[0] == 100 && b[1] is >= 64 and <= 127)      // 100.64.0.0/10 CGNAT
                || (b[0] == 169 && b[1] == 254)                   // 169.254.0.0/16 Link-local / Cloud Metadata
                || (b[0] == 172 && b[1] is >= 16 and <= 31)       // 172.16.0.0/12 RFC1918
                || (b[0] == 192 && b[1] == 168)                   // 192.168.0.0/16 RFC1918
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)        // 192.0.0.0/24 IETF
                || (b[0] == 198 && b[1] is 18 or 19)              // 198.18.0.0/15 Benchmarking
                || b[0] >= 224;                                   // Multicast & Reserved
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6Teredo)
                return true;
            var b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true;               // fc00::/7 Unique Local
            if (b[0] == 0 && b[1] == 0 && b[2] == 0 && b[3] == 0) return true; // :: / ::1 / reserved
        }

        return false;
    }
}
