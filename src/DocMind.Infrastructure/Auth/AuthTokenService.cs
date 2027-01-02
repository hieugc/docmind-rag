using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Auth;

public sealed class AuthTokenService(IOptions<AuthOptions> authOptions)
{
    public static string HashToken(string rawToken)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

    public string CreateSignedToken(AuthClaimPayload payload)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        var payloadB64 = Base64UrlEncode(json);
        var sig = ComputeHmac(payloadB64);
        return $"{payloadB64}.{sig}";
    }

    public AuthClaimPayload? ValidateToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var parts = token.Split('.');
        if (parts.Length != 2) return null;

        var expectedSig = ComputeHmac(parts[0]);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(parts[1]),
                Encoding.UTF8.GetBytes(expectedSig)))
            return null;

        try
        {
            var bytes = Base64UrlDecode(parts[0]);
            var payload = JsonSerializer.Deserialize<AuthClaimPayload>(bytes);
            if (payload is null || payload.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                return null;
            return payload;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Validates a standard 3-part RFC 7519 Bearer JWT (HS256 or RS256) signed by an integrating host application.
    /// Extracts <c>tenant_id</c> (GUID) and <c>sub</c> (OwnerUserId), never elevating host JWTs to GlobalAdmin.
    /// </summary>
    public async Task<AuthClaimPayload?> ValidateHostJwtAsync(
        string jwt,
        Func<Guid, CancellationToken, Task<string?>> resolveSigningKeyRefAsync,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return null;
        var parts = jwt.Split('.');
        if (parts.Length != 3) return null;

        try
        {
            using var headerDoc = JsonDocument.Parse(Base64UrlDecode(parts[0]));
            var alg = headerDoc.RootElement.TryGetProperty("alg", out var algEl) ? algEl.GetString() : null;
            if (alg is not ("HS256" or "RS256"))
                return null;

            using var payloadDoc = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            var root = payloadDoc.RootElement;
            if (!root.TryGetProperty("tenant_id", out var tidEl) || !Guid.TryParse(tidEl.GetString(), out var tenantId) || tenantId == Guid.Empty)
                return null;
            if (!root.TryGetProperty("sub", out var subEl) || string.IsNullOrWhiteSpace(subEl.GetString()))
                return null;
            var ownerUserId = subEl.GetString()!.Trim();
            if (ownerUserId.Length > 128)
                return null;

            var now = DateTimeOffset.UtcNow;
            if (!root.TryGetProperty("exp", out var expEl) || !expEl.TryGetInt64(out var expSec))
                return null;
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expSec);
            if (expiresAt <= now)
                return null;

            if (root.TryGetProperty("nbf", out var nbfEl) && nbfEl.TryGetInt64(out var nbfSec))
            {
                if (DateTimeOffset.FromUnixTimeSeconds(nbfSec) > now.AddMinutes(2))
                    return null;
            }

            DateTimeOffset? issuedAt = root.TryGetProperty("iat", out var iatEl) && iatEl.TryGetInt64(out var iatSec)
                ? DateTimeOffset.FromUnixTimeSeconds(iatSec)
                : null;

            var keyRef = await resolveSigningKeyRefAsync(tenantId, ct);
            if (string.IsNullOrWhiteSpace(keyRef))
                return null;
            if (!authOptions.Value.TenantSigningKeys.TryGetValue(keyRef, out var rawKey) || string.IsNullOrWhiteSpace(rawKey))
                return null;

            var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
            var signature = Base64UrlDecode(parts[2]);

            bool verified;
            if (alg == "HS256")
            {
                using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(rawKey));
                var expected = hmac.ComputeHash(signingInput);
                verified = CryptographicOperations.FixedTimeEquals(expected, signature);
            }
            else
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(rawKey);
                verified = rsa.VerifyData(signingInput, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }

            if (!verified)
                return null;

            var label = root.TryGetProperty("name", out var nameEl) && !string.IsNullOrWhiteSpace(nameEl.GetString())
                ? nameEl.GetString()!.Trim()
                : ownerUserId;
            return new AuthClaimPayload(
                AccountId: null,
                TenantId: tenantId,
                Role: "Recruiter",
                Label: label,
                ExpiresAtUtc: expiresAt,
                IssuedAtUtc: issuedAt,
                OwnerUserId: ownerUserId);
        }
        catch
        {
            return null;
        }
    }

    public static string CreateHostJwtHs256(
        Guid tenantId,
        string subjectUserId,
        string sharedSecret,
        DateTimeOffset expiresAtUtc,
        string? name = null)
    {
        var header = Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}"""));
        var payloadObj = new Dictionary<string, object?>
        {
            ["tenant_id"] = tenantId.ToString("D"),
            ["sub"] = subjectUserId,
            ["exp"] = expiresAtUtc.ToUnixTimeSeconds(),
            ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["name"] = name ?? subjectUserId
        };
        var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payloadObj));
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(sharedSecret));
        var sig = Base64UrlEncode(hmac.ComputeHash(Encoding.ASCII.GetBytes($"{header}.{payload}")));
        return $"{header}.{payload}.{sig}";
    }

    private string ComputeHmac(string data)
    {
        var keyBytes = Encoding.UTF8.GetBytes(authOptions.Value.SigningKey);
        using var hmac = new HMACSHA256(keyBytes);
        return Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(data)));
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}
