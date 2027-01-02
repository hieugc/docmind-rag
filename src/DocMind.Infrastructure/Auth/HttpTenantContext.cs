using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Auth;

public sealed class MutableTenantContext : IAccessContext
{
    public Guid TenantId { get; private set; }
    public Guid? AccountId { get; private set; }
    public string OwnerUserId { get; private set; } = AccessOwnership.SystemOwner;
    public AccessScopeMode ScopeMode { get; private set; } = AccessScopeMode.SelfOnly;
    public string Role { get; private set; } = "Admin";
    public bool IsAdmin => Role.Equals("Admin", StringComparison.OrdinalIgnoreCase);
    public bool IsAuthenticated { get; private set; }

    public void Set(
        Guid tenantId,
        Guid? accountId,
        string role,
        bool isAuthenticated,
        string? ownerUserId = null,
        AccessScopeMode scopeMode = AccessScopeMode.SelfOnly)
    {
        TenantId = tenantId;
        AccountId = accountId;
        OwnerUserId = AccessOwnership.NormalizeOwner(ownerUserId ?? accountId?.ToString("D"));
        ScopeMode = scopeMode;
        Role = role;
        IsAuthenticated = isAuthenticated;
    }
}

public sealed class HttpTenantContext(
    IHttpContextAccessor httpContextAccessor,
    MutableTenantContext fallbackContext,
    IOptions<AuthOptions> authOptions) : IAccessContext
{
    private AuthClaimPayload? CurrentClaims
        => httpContextAccessor.HttpContext?.Items.TryGetValue(AuthItemKeys.Claims, out var raw) == true
            ? raw as AuthClaimPayload
            : null;

    public Guid TenantId
    {
        get
        {
            // Explicit child/worker scopes (e.g. GlobalAdmin repair or background jobs) take precedence over ambient HttpContext.
            if (fallbackContext.TenantId != Guid.Empty) return fallbackContext.TenantId;
            if (CurrentClaims is { } c) return c.TenantId;
            return authOptions.Value.DemoTenantId;
        }
    }

    public Guid? AccountId
        => fallbackContext.TenantId != Guid.Empty
            ? fallbackContext.AccountId
            : CurrentClaims?.AccountId;

    public string OwnerUserId
    {
        get
        {
            if (fallbackContext.TenantId != Guid.Empty) return fallbackContext.OwnerUserId;
            if (CurrentClaims is { } c)
                return AccessOwnership.NormalizeOwner(c.OwnerUserId ?? c.AccountId?.ToString("D"));
            return AccessOwnership.SystemOwner;
        }
    }

    public AccessScopeMode ScopeMode
        => fallbackContext.TenantId != Guid.Empty ? fallbackContext.ScopeMode : AccessScopeMode.SelfOnly;

    public string Role
    {
        get
        {
            if (fallbackContext.TenantId != Guid.Empty) return fallbackContext.Role;
            if (CurrentClaims is { } c) return c.Role;
            return authOptions.Value.Mode.Equals("DemoBypass", StringComparison.OrdinalIgnoreCase)
                ? "Admin"
                : "Anonymous";
        }
    }

    public bool IsAdmin => Role.Equals("Admin", StringComparison.OrdinalIgnoreCase);

    public bool IsAuthenticated
        => fallbackContext.TenantId != Guid.Empty
            ? fallbackContext.IsAuthenticated
            : CurrentClaims is not null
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
    DateTimeOffset? IssuedAtUtc = null,
    string? OwnerUserId = null);
