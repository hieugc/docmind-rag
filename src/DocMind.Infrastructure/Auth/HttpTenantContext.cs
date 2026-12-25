using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Auth;

public sealed class MutableTenantContext : ITenantContext
{
    public Guid TenantId { get; private set; }
    public Guid? AccountId { get; private set; }
    public string Role { get; private set; } = "Admin";
    public bool IsAdmin => Role.Equals("Admin", StringComparison.OrdinalIgnoreCase);
    public bool IsAuthenticated { get; private set; }

    public void Set(Guid tenantId, Guid? accountId, string role, bool isAuthenticated)
    {
        TenantId = tenantId;
        AccountId = accountId;
        Role = role;
        IsAuthenticated = isAuthenticated;
    }
}

public sealed class HttpTenantContext(
    IHttpContextAccessor httpContextAccessor,
    MutableTenantContext fallbackContext,
    IOptions<AuthOptions> authOptions) : ITenantContext
{
    private AuthClaimPayload? CurrentClaims
        => httpContextAccessor.HttpContext?.Items.TryGetValue(AuthItemKeys.Claims, out var raw) == true
            ? raw as AuthClaimPayload
            : null;

    public Guid TenantId
    {
        get
        {
            if (CurrentClaims is { } c) return c.TenantId;
            if (fallbackContext.TenantId != Guid.Empty) return fallbackContext.TenantId;
            return authOptions.Value.DemoTenantId;
        }
    }

    public Guid? AccountId => CurrentClaims?.AccountId ?? fallbackContext.AccountId;

    public string Role
    {
        get
        {
            if (CurrentClaims is { } c) return c.Role;
            if (fallbackContext.TenantId != Guid.Empty) return fallbackContext.Role;
            return authOptions.Value.Mode.Equals("DemoBypass", StringComparison.OrdinalIgnoreCase)
                ? "Admin"
                : "Anonymous";
        }
    }

    public bool IsAdmin => Role.Equals("Admin", StringComparison.OrdinalIgnoreCase);

    public bool IsAuthenticated
        => CurrentClaims is not null
        || fallbackContext.IsAuthenticated
        || authOptions.Value.Mode.Equals("DemoBypass", StringComparison.OrdinalIgnoreCase);
}

public static class AuthItemKeys
{
    public const string Claims = "DocMind.AuthClaims";
    public const string CookieName = "docmind_token";
}

public sealed record AuthClaimPayload(
    Guid? AccountId,
    Guid TenantId,
    string Role,
    string Label,
    DateTimeOffset ExpiresAtUtc);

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

public sealed class DbQuotaService(
    ITenantContext tenantContext,
    IDocumentStore store,
    IOptions<AuthOptions> authOptions,
    ISystemSettingsProvider? settingsProvider = null,
    IOptions<IngestionOptions>? ingestionOptions = null) : IQuotaService
{
    public async Task<QuotaCheckResult> TryConsumeRequestAsync(CancellationToken ct = default)
    {
        if (tenantContext.AccountId is Guid accountId)
            return await store.TryConsumeAccountRequestAsync(accountId, ct);

        if (authOptions.Value.Mode.Equals("DemoBypass", StringComparison.OrdinalIgnoreCase)
            || tenantContext.IsAdmin
            || tenantContext.IsAuthenticated)
        {
            return new QuotaCheckResult(true, RemainingToday: int.MaxValue, MaxRequestsPerDay: int.MaxValue);
        }

        return new QuotaCheckResult(false, "unauthorized");
    }

    public async Task<QuotaStatus?> GetCurrentQuotaAsync(CancellationToken ct = default)
    {
        var isBypass = authOptions.Value.Mode.Equals("DemoBypass", StringComparison.OrdinalIgnoreCase);
        var effectiveSettings = settingsProvider is not null ? await settingsProvider.GetCurrentAsync(ct) : null;
        var defaultMaxDocs = effectiveSettings?.DefaultMaxDocumentsPerAccount
            ?? Math.Clamp(ingestionOptions?.Value.DefaultMaxDocumentsPerAccount ?? 10, 1, 1000);
        var defaultMaxTotalOcr = ingestionOptions?.Value.DefaultMaxTotalOcrPagesPerAccount ?? 100;
        var defaultMaxPerFile = effectiveSettings?.MaxOcrPagesPerFile ?? ingestionOptions?.Value.MaxOcrPagesPerFile ?? 30;
        var defaultMaxPerDay = effectiveSettings?.MaxOcrPagesPerDay ?? ingestionOptions?.Value.MaxOcrPagesPerDay ?? 100;
        var defaultMaxFileBytes = ingestionOptions?.Value.MaxFileSizeBytes ?? 25L * 1024 * 1024;

        if (tenantContext.AccountId is Guid accountId)
        {
            var acct = await store.GetAccountByIdAsync(accountId, ct);
            if (acct is null) return null;

            var accountDocsUsed = await store.CountLogicalDocumentsAsync(ct);
            return new QuotaStatus(
                TenantId: acct.TenantId,
                Role: acct.Role.ToString(),
                Label: acct.Label,
                RequestsUsedToday: acct.RequestsUsedToday,
                MaxRequestsPerDay: acct.MaxRequestsPerDay,
                MaxNotebooks: acct.MaxNotebooks,
                MaxDocuments: acct.MaxDocuments,
                MaxFileSizeBytes: acct.MaxFileSizeBytes,
                QuotaResetAtUtc: acct.QuotaResetAtUtc,
                ExpiresAtUtc: acct.ExpiresAtUtc,
                IsBypass: false,
                DocumentsUsed: accountDocsUsed,
                TotalOcrPagesUsed: acct.TotalOcrPagesUsed,
                MaxTotalOcrPages: acct.MaxTotalOcrPages ?? defaultMaxTotalOcr,
                MaxOcrPagesPerFile: acct.MaxOcrPagesPerFile ?? defaultMaxPerFile,
                MaxOcrPagesPerDay: acct.MaxOcrPagesPerDay ?? defaultMaxPerDay);
        }

        if (!isBypass && !tenantContext.IsAuthenticated)
            return null;

        var docsUsed = await store.CountLogicalDocumentsAsync(ct);
        return new QuotaStatus(
            TenantId: tenantContext.TenantId,
            Role: tenantContext.Role,
            Label: tenantContext.IsAdmin ? "Admin Workspace" : "Demo Workspace",
            RequestsUsedToday: 0,
            MaxRequestsPerDay: 9999,
            MaxNotebooks: 999,
            MaxDocuments: defaultMaxDocs,
            MaxFileSizeBytes: defaultMaxFileBytes,
            QuotaResetAtUtc: new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero),
            ExpiresAtUtc: DateTimeOffset.UtcNow.AddYears(1),
            IsBypass: isBypass,
            DocumentsUsed: docsUsed,
            TotalOcrPagesUsed: 0,
            MaxTotalOcrPages: null,
            MaxOcrPagesPerFile: defaultMaxPerFile,
            MaxOcrPagesPerDay: defaultMaxPerDay);
    }
}
