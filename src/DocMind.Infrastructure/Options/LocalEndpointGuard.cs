using System.Net;
using System.Net.Sockets;

namespace DocMind.Infrastructure.Options;

public static class LocalEndpointGuard
{
    public static bool IsAllowedLocalUri(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
            return false;
        if (!Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        if (uri.IsLoopback)
            return true;

        var host = uri.Host.Trim('[', ']');
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (IPAddress.TryParse(host, out var ip))
            return IsPrivateOrLoopback(ip);

        // Single-label container/service hostnames (e.g. ollama, tei, minio, host.docker.internal) or .local/.internal
        if (!host.Contains('.', StringComparison.Ordinal)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static void EnsureAllowedProvider(
        bool localOnly,
        string role,
        string provider,
        bool isMock,
        string? baseUrl)
    {
        if (!localOnly || isMock)
            return;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException(
                $"Ai:LocalOnly=true blocks {role} provider '{provider}' without an explicit local/private BaseUrl.");
        }
        if (!IsAllowedLocalUri(baseUrl))
        {
            throw new InvalidOperationException(
                $"Ai:LocalOnly=true blocks non-local {role} endpoint '{baseUrl}'. Only loopback or private network endpoints are permitted.");
        }
    }

    public static void EnsureAllowedEndpoint(bool localOnly, string role, string? endpoint)
    {
        if (!localOnly)
            return;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new InvalidOperationException(
                $"Ai:LocalOnly=true blocks {role} without an explicit local/private endpoint.");
        }
        if (!IsAllowedLocalUri(endpoint))
        {
            throw new InvalidOperationException(
                $"Ai:LocalOnly=true blocks non-local {role} endpoint '{endpoint}'. Only loopback or private network endpoints are permitted.");
        }
    }

    private static bool IsPrivateOrLoopback(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 169 && bytes[1] == 254);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = ip.GetAddressBytes();
            // fc00::/7 (Unique Local Address) or fe80::/10 (Link-Local)
            return (bytes[0] & 0xFE) == 0xFC
                || (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80);
        }

        return false;
    }
}
