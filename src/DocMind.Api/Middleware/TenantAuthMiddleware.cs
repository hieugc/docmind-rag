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

            AuthClaimPayload? claims = null;
            var usedCookieAuth = false;

            if (context.Request.Headers.TryGetValue("X-Admin-Key", out var adminKeyHeader)
                && !string.IsNullOrWhiteSpace(authOpts.AdminApiKey)
                && CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(Encoding.UTF8.GetBytes(adminKeyHeader.ToString())),
                    SHA256.HashData(Encoding.UTF8.GetBytes(authOpts.AdminApiKey))))
            {
                claims = new AuthClaimPayload(null, authOpts.DemoTenantId, "Admin", "Admin", DateTimeOffset.UtcNow.AddDays(1));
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
                    var parsed = tokenSvc.ValidateToken(rawToken);
                    if (parsed is not null)
                    {
                        if (parsed.AccountId is { } acctId)
                        {
                            var acct = await store.GetAccountByIdAsync(acctId, context.RequestAborted);
                            if (acct is not null && !acct.IsRevoked && acct.ExpiresAtUtc > DateTimeOffset.UtcNow)
                                claims = parsed;
                        }
                        else
                        {
                            claims = parsed;
                        }
                    }
                }
            }

            if (claims is not null)
            {
                context.Items[AuthItemKeys.Claims] = claims;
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
                if (secFetchSite.Equals("cross-site", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new { error = "Cross-site state-changing request rejected.", code = "csrf_rejected" });
                    return;
                }

                if (context.Request.Headers.TryGetValue("Origin", out var originHeader) && !string.IsNullOrWhiteSpace(originHeader))
                {
                    var config = context.RequestServices.GetRequiredService<IConfiguration>();
                    var allowed = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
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
}
