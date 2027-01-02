using System.Security.Cryptography;
using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Api.Middleware;

public static class TenantAuthMiddlewareExtensions
{
    public static IApplicationBuilder UseTenantAuth(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value?.TrimEnd('/') ?? string.Empty;
            if (path.Equals("/health/live", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/health/ready", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }

            var authOpts = context.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value;
            var tokenSvc = context.RequestServices.GetRequiredService<AuthTokenService>();
            var store = context.RequestServices.GetRequiredService<IDocumentStore>();
            var settingsProvider = context.RequestServices.GetService<ISystemSettingsProvider>();

            AuthClaimPayload? claims = null;
            string? authSource = null;
            var usedCookieAuth = false;

            if (context.Request.Headers.TryGetValue("X-Admin-Key", out var adminKeyHeader)
                && !string.IsNullOrWhiteSpace(authOpts.AdminApiKey)
                && CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(Encoding.UTF8.GetBytes(adminKeyHeader.ToString())),
                    SHA256.HashData(Encoding.UTF8.GetBytes(authOpts.AdminApiKey))))
            {
                claims = new AuthClaimPayload(null, authOpts.DemoTenantId, "Admin", "Admin", DateTimeOffset.UtcNow.AddDays(1));
                authSource = "AdminKey";
            }
            else
            {
                string? rawToken = null;
                if (context.Request.Headers.Authorization.FirstOrDefault() is { } authHeader
                    && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    rawToken = authHeader["Bearer ".Length..].Trim();
                }
                else if (context.Request.Cookies.TryGetValue(AuthItemKeys.CookieName, out var cookieToken))
                {
                    rawToken = cookieToken;
                    usedCookieAuth = true;
                }

                if (!string.IsNullOrWhiteSpace(rawToken))
                {
                    if (!usedCookieAuth && rawToken.Count(c => c == '.') == 2)
                    {
                        var tenantPolicy = context.RequestServices.GetService<ITenantPolicyStore>();
                        if (tenantPolicy is not null)
                        {
                            var jwtClaims = await tokenSvc.ValidateHostJwtAsync(
                                rawToken,
                                async (tid, tokenCt) => (await tenantPolicy.GetTenantAsync(tid, tokenCt))?.SigningKeyRef,
                                context.RequestAborted);
                            if (jwtClaims is not null)
                            {
                                claims = jwtClaims;
                                authSource = "HostJwt";
                            }
                        }
                    }

                    var parsed = claims is null ? tokenSvc.ValidateToken(rawToken) : null;
                    if (parsed is not null)
                    {
                        var lookupCt = path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase)
                            ? CancellationToken.None
                            : context.RequestAborted;
                        if (parsed.AccountId is { } acctId)
                        {
                            var acct = await store.GetAccountByIdAsync(acctId, lookupCt);
                            var notRevokedByTime = acct?.TokensNotBeforeUtc is not { } nbf
                                || (parsed.IssuedAtUtc is { } iat && iat >= nbf);
                            if (acct is not null && !acct.IsRevoked && acct.ExpiresAtUtc > DateTimeOffset.UtcNow && notRevokedByTime)
                            {
                                claims = parsed;
                                authSource = "SignedToken";
                            }
                        }
                        else
                        {
                            var adminNotBefore = settingsProvider is not null
                                ? await settingsProvider.GetAdminTokensNotBeforeUtcAsync(lookupCt)
                                : null;
                            if (adminNotBefore is null || (parsed.IssuedAtUtc is { } iat && iat >= adminNotBefore.Value))
                            {
                                claims = parsed;
                                authSource = "SignedToken";
                            }
                        }
                    }
                }
            }

            if (claims is not null)
            {
                context.Items[AuthItemKeys.Claims] = claims;
                if (authSource is not null)
                    context.Items[AuthItemKeys.AuthSource] = authSource;
            }

            var isEnforced = !authOpts.Mode.Equals("DemoBypass", StringComparison.OrdinalIgnoreCase);
            var isPublic = path.Equals("/api/health", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/auth/redeem", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/auth/admin/login", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase)
                || !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);

            if (isEnforced && !isPublic && claims is null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "Authentication required.", code = "auth_required" });
                return;
            }

            if (isEnforced && usedCookieAuth && IsStateChangingMethod(context.Request.Method))
            {
                var secFetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
                // Step 1: Always reject explicit cross-site fetches.
                if (secFetchSite.Equals("cross-site", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new { error = "Cross-site state-changing request rejected.", code = "csrf_rejected" });
                    return;
                }

                // Step 2: Whenever Origin is present, it MUST match host origin or the effective allowed origins
                // (including the Development localhost:3000 fallback matching Program.cs CORS; never bypassed by Sec-Fetch-Site).
                if (context.Request.Headers.TryGetValue("Origin", out var originHeader) && !string.IsNullOrWhiteSpace(originHeader))
                {
                    var config = context.RequestServices.GetRequiredService<IConfiguration>();
                    var env = context.RequestServices.GetRequiredService<IWebHostEnvironment>();
                    var allowed = ResolveAllowedOrigins(config, env);
                    var originVal = originHeader.ToString().TrimEnd('/');
                    var hostOrigin = $"{context.Request.Scheme}://{context.Request.Host}";
                    if (!originVal.Equals(hostOrigin, StringComparison.OrdinalIgnoreCase)
                        && !allowed.Any(a => a.TrimEnd('/').Equals(originVal, StringComparison.OrdinalIgnoreCase)))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await context.Response.WriteAsJsonAsync(new { error = "Untrusted request origin.", code = "csrf_rejected" });
                        return;
                    }
                }
                else
                {
                    // Step 3: When Origin is absent, accept only Sec-Fetch-Site: same-origin.
                    // Outside Development (or when Auth:RequireStrictCsrfOrigin=true), fail closed if both headers are absent.
                    var env = context.RequestServices.GetRequiredService<IWebHostEnvironment>();
                    var strictCsrf = authOpts.RequireStrictCsrfOrigin ?? !env.IsDevelopment();
                    var hasFetchSite = !string.IsNullOrWhiteSpace(secFetchSite);
                    var isSameOriginFetch = secFetchSite.Equals("same-origin", StringComparison.OrdinalIgnoreCase);
                    if ((hasFetchSite && !isSameOriginFetch) || (!hasFetchSite && strictCsrf))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await context.Response.WriteAsJsonAsync(new { error = "Missing or invalid same-origin CSRF header.", code = "csrf_rejected" });
                        return;
                    }
                }
            }

            var isChunkEdit = HttpMethods.IsPatch(context.Request.Method)
                && path.StartsWith("/api/chunks/", StringComparison.OrdinalIgnoreCase);
            var isDocPageReOcr = path.StartsWith("/api/documents/", StringComparison.OrdinalIgnoreCase)
                && (path.EndsWith("/ocr-pages", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith("/re-ocr", StringComparison.OrdinalIgnoreCase));

            var requiresAdmin = path.StartsWith("/api/admin/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/api/eval/", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/demo/seed", StringComparison.OrdinalIgnoreCase)
                || isChunkEdit
                || isDocPageReOcr;

            if (requiresAdmin && isEnforced && claims?.Role != "Admin")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "Admin role required.", code = "admin_required" });
                return;
            }

            await next();
        });
    }

    private static bool IsStateChangingMethod(string method)
        => HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);

    /// <summary>
    /// Resolves effective allowed origins shared by both CORS policy and cookie CSRF origin checks.
    /// Outside Development, returns an empty list when <c>Cors:AllowedOrigins</c> is unset (fail-closed).
    /// </summary>
    internal static string[] ResolveAllowedOrigins(IConfiguration config, IHostEnvironment env)
    {
        var configured = config.GetSection("Cors:AllowedOrigins").Get<string[]>();
        if (configured is { Length: > 0 })
            return configured;
        return env.IsDevelopment()
            ? ["http://localhost:3000", "http://127.0.0.1:3000"]
            : [];
    }
}
