using DocMind.Application.Abstractions;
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
    public const string AuthSource = "DocMind.AuthSource";
    public const string CookieName = "docmind_token";
}

public sealed record AuthClaimPayload(
    Guid? AccountId,
    Guid TenantId,
    string Role,
    string Label,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? IssuedAtUtc = null);
