using System.Security.Cryptography;
using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Api.Endpoints;

public static class AuthAndAdminEndpoints
{
    public static void MapAuthAndAdminEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/health", async (
            AiModelRouter router,
            IOptions<AuthOptions> auth,
            IReranker reranker,
            CancellationToken ct) =>
        {
            var resolvedOcr = await router.ResolveRoleSettingsAsync(AiRoutingRole.VisionOcr, ct);
            var resolvedChat = await router.ResolveRoleSettingsAsync(AiRoutingRole.Chat, ct);
            var resolvedEmb = await router.ResolveEmbeddingSettingsAsync(ct);
            const string storeType = "PostgreSQL+pgvector";
            return Results.Ok(new
            {
                status = "healthy",
                provider = resolvedChat.Provider,
                chatModel = resolvedChat.Model,
                ocrProvider = resolvedOcr.Provider,
                ocrModel = resolvedOcr.Model,
                embeddingProvider = resolvedEmb.Provider,
                embeddingModel = resolvedEmb.Model,
                store = storeType,
                authMode = auth.Value.Mode,
                rerankEnabled = reranker.IsEnabled
            });
        });

        app.MapGet("/api/auth/me", async (IQuotaService quotaService, IOptions<AuthOptions> auth, CancellationToken ct) =>
        {
            var quota = await quotaService.GetCurrentQuotaAsync(ct);
            if (quota is null) return Results.Unauthorized();
            return Results.Ok(new { authMode = auth.Value.Mode, quota });
        });

        app.MapPost("/api/auth/redeem", async (
            RedeemInviteRequest req,
            IDocumentStore store,
            AuthTokenService tokenSvc,
            HttpContext httpContext,
            IWebHostEnvironment env,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.InviteToken))
                return Results.BadRequest(new { error = "Invite token is required." });

            var tokenHash = AuthTokenService.HashToken(req.InviteToken.Trim());
            var account = await store.GetAccountByTokenHashAsync(tokenHash, ct);
            if (account is null || account.IsRevoked)
                return Results.Json(new { error = "Invalid or revoked invite token.", code = "account_revoked" }, statusCode: 401);

            if (account.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                return Results.Json(new { error = "Invite token has expired.", code = "account_expired" }, statusCode: 401);

            if (account.InviteRedeemedAtUtc is null)
            {
                account.InviteRedeemedAtUtc = DateTimeOffset.UtcNow;
                await store.SaveAccountAsync(account, ct);
            }

            var claims = new AuthClaimPayload(account.Id, account.TenantId, account.Role.ToString(), account.Label, account.ExpiresAtUtc);
            var jwt = tokenSvc.CreateSignedToken(claims);

            httpContext.Response.Cookies.Append(AuthItemKeys.CookieName, jwt, new CookieOptions
            {
                HttpOnly = true,
                Secure = !env.IsDevelopment() || httpContext.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Expires = account.ExpiresAtUtc
            });

            return Results.Ok(new
            {
                token = jwt,
                tenantId = account.TenantId,
                role = account.Role.ToString(),
                label = account.Label,
                expiresAtUtc = account.ExpiresAtUtc
            });
        }).RequireRateLimiting("auth-redeem");

        app.MapPost("/api/auth/login", async (
            PasswordLoginRequest req,
            IDocumentStore store,
            AuthTokenService tokenSvc,
            HttpContext httpContext,
            IWebHostEnvironment env,
            CancellationToken ct) =>
        {
            var normalizedEmail = PasswordHasher.NormalizeEmail(req.Email);
            if (normalizedEmail is null || string.IsNullOrEmpty(req.Password))
                return Results.BadRequest(new { error = "Email and password are required." });

            var account = await store.GetAccountByEmailAsync(normalizedEmail, ct);
            if (account is null || !PasswordHasher.VerifyPassword(req.Password, account.PasswordHash))
                return Results.Json(new { error = "Invalid email or password.", code = "invalid_credentials" }, statusCode: 401);

            if (account.IsRevoked)
                return Results.Json(new { error = "Account has been revoked.", code = "account_revoked" }, statusCode: 401);

            if (account.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                return Results.Json(new { error = "Account has expired.", code = "account_expired" }, statusCode: 401);

            var claims = new AuthClaimPayload(account.Id, account.TenantId, account.Role.ToString(), account.Label, account.ExpiresAtUtc);
            var jwt = tokenSvc.CreateSignedToken(claims);

            httpContext.Response.Cookies.Append(AuthItemKeys.CookieName, jwt, BuildSessionCookieOptions(httpContext, env, account.ExpiresAtUtc));

            return Results.Ok(new
            {
                token = jwt,
                tenantId = account.TenantId,
                role = account.Role.ToString(),
                label = account.Label,
                email = account.Email,
                expiresAtUtc = account.ExpiresAtUtc
            });
        }).RequireRateLimiting("auth-redeem");

        app.MapPost("/api/auth/admin/login", (
            AdminLoginRequest req,
            IOptions<AuthOptions> auth,
            AuthTokenService tokenSvc,
            HttpContext httpContext,
            IWebHostEnvironment env) =>
        {
            if (string.IsNullOrWhiteSpace(req.AdminKey) || string.IsNullOrWhiteSpace(auth.Value.AdminApiKey))
                return Results.Json(new { error = "Admin key is required.", code = "invalid_credentials" }, statusCode: 401);

            var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(req.AdminKey.Trim()));
            var configuredHash = SHA256.HashData(Encoding.UTF8.GetBytes(auth.Value.AdminApiKey.Trim()));
            if (!CryptographicOperations.FixedTimeEquals(suppliedHash, configuredHash))
                return Results.Json(new { error = "Invalid admin key.", code = "invalid_credentials" }, statusCode: 401);

            var expiresAt = DateTimeOffset.UtcNow.AddHours(24);
            var claims = new AuthClaimPayload(null, auth.Value.DemoTenantId, nameof(AccountRole.Admin), "Admin Workspace", expiresAt);
            var jwt = tokenSvc.CreateSignedToken(claims);

            httpContext.Response.Cookies.Append(AuthItemKeys.CookieName, jwt, BuildSessionCookieOptions(httpContext, env, expiresAt));

            return Results.Ok(new
            {
                tenantId = auth.Value.DemoTenantId,
                role = nameof(AccountRole.Admin),
                label = "Admin Workspace",
                expiresAtUtc = expiresAt
            });
        }).RequireRateLimiting("auth-redeem");

        app.MapPost("/api/auth/logout", (HttpResponse response) =>
        {
            response.Cookies.Delete(AuthItemKeys.CookieName);
            return Results.NoContent();
        });

        app.MapGet("/api/admin/accounts", async (IDocumentStore store, CancellationToken ct) =>
        {
            var accounts = await store.ListAccountsAsync(ct);
            return Results.Ok(accounts.Select(a => new
            {
                a.Id,
                a.Label,
                email = a.Email,
                hasPassword = !string.IsNullOrEmpty(a.PasswordHash),
                role = a.Role.ToString(),
                a.TenantId,
                a.MaxNotebooks,
                a.MaxDocuments,
                a.MaxFileSizeBytes,
                a.MaxRequestsPerDay,
                a.RequestsUsedToday,
                a.QuotaResetAtUtc,
                a.ExpiresAtUtc,
                a.IsRevoked,
                a.InviteRedeemedAtUtc,
                a.CreatedAtUtc
            }));
        });

        app.MapPost("/api/admin/accounts", async (
            CreateAccountRequest req,
            IDocumentStore store,
            ISystemSettingsProvider settingsProvider,
            DocumentIngestionService ingestion,
            IOptions<ApiOptions> apiOptions,
            HttpContext httpContext,
            IWebHostEnvironment env,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Label))
                return Results.BadRequest(new { error = "Account label is required." });
            if (req.MaxOcrPagesPerFile is < 0 || req.MaxOcrPagesPerDay is < 0)
                return Results.BadRequest(new { error = "OCR page limits cannot be negative." });

            var normalizedEmail = PasswordHasher.NormalizeEmail(req.Email);
            if (normalizedEmail is not null)
            {
                if (!normalizedEmail.Contains('@') || normalizedEmail.StartsWith('@') || normalizedEmail.EndsWith('@') || normalizedEmail.Length > 320)
                    return Results.BadRequest(new { error = "Email address is invalid." });
                if (await store.GetAccountByEmailAsync(normalizedEmail, ct) is not null)
                    return Results.Conflict(new { error = "An account with that email already exists.", code = "email_already_exists" });
            }

            string? passwordHash = null;
            if (!string.IsNullOrEmpty(req.Password))
            {
                if (req.Password.Length < 8)
                    return Results.BadRequest(new { error = "Password must be at least 8 characters." });
                if (normalizedEmail is null)
                    return Results.BadRequest(new { error = "Email is required when setting a password." });
                passwordHash = PasswordHasher.HashPassword(req.Password);
            }

            var effectiveSettings = await settingsProvider.GetCurrentAsync(ct);
            var maxDocuments = req.MaxDocuments > 0
                ? Math.Clamp(req.MaxDocuments, 1, 1000)
                : effectiveSettings.DefaultMaxDocumentsPerAccount;

            var rawToken = $"dm_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
            var maxUploadBytes = Math.Clamp(apiOptions.Value.MaxUploadBytes, 1024L, 512L * 1024 * 1024);
            var account = new ProvisionedAccount
            {
                Label = req.Label.Trim(),
                Email = normalizedEmail,
                PasswordHash = passwordHash,
                Role = AccountRole.Recruiter,
                InviteTokenHash = AuthTokenService.HashToken(rawToken),
                MaxNotebooks = Math.Clamp(req.MaxNotebooks, 1, 50),
                MaxDocuments = maxDocuments,
                MaxFileSizeBytes = Math.Clamp(req.MaxFileSizeBytes, 1024, maxUploadBytes),
                MaxRequestsPerDay = Math.Clamp(req.MaxRequestsPerDay, 1, 1000),
                MaxOcrPagesPerFile = req.MaxOcrPagesPerFile,
                MaxOcrPagesPerDay = req.MaxOcrPagesPerDay,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(Math.Clamp(req.TtlHours, 1, 24 * 30))
            };

            await store.SaveAccountAsync(account, ct);

            if (req.SeedSampleDocs)
            {
                var sampleDir = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "..", "docs", "sample-docs"));
                if (Directory.Exists(sampleDir))
                {
                    var hadClaims = httpContext.Items.TryGetValue(AuthItemKeys.Claims, out var originalClaims);
                    httpContext.Items[AuthItemKeys.Claims] = new AuthClaimPayload(account.Id, account.TenantId,
                        account.Role.ToString(), account.Label, account.ExpiresAtUtc);
                    try
                    {
                        var nb = await store.EnsureDefaultNotebookAsync(ct);
                        foreach (var path in Directory.GetFiles(sampleDir, "*.md"))
                        {
                            await using var fs = File.OpenRead(path);
                            await ingestion.IngestAsync(fs, Path.GetFileName(path), "text/markdown", fs.Length, nb.Id, ct);
                        }
                    }
                    finally
                    {
                        if (hadClaims) httpContext.Items[AuthItemKeys.Claims] = originalClaims;
                        else httpContext.Items.Remove(AuthItemKeys.Claims);
                    }
                }
            }

            return Results.Created($"/api/admin/accounts/{account.Id}", new
            {
                account.Id,
                account.Label,
                email = account.Email,
                hasPassword = !string.IsNullOrEmpty(account.PasswordHash),
                account.TenantId,
                inviteToken = rawToken,
                account.MaxNotebooks,
                account.MaxDocuments,
                account.MaxFileSizeBytes,
                account.MaxRequestsPerDay,
                account.ExpiresAtUtc
            });
        });

        app.MapPost("/api/admin/accounts/{id:guid}/revoke", async (Guid id, IDocumentStore store, CancellationToken ct) =>
        {
            var account = await store.GetAccountByIdAsync(id, ct);
            if (account is null) return Results.NotFound();
            account.IsRevoked = true;
            await store.SaveAccountAsync(account, ct);
            return Results.Ok(new { account.Id, account.IsRevoked });
        });
    }

    private static CookieOptions BuildSessionCookieOptions(HttpContext httpContext, IWebHostEnvironment env, DateTimeOffset expiresAt)
        => new()
        {
            HttpOnly = true,
            Secure = !env.IsDevelopment() || httpContext.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Expires = expiresAt
        };
}
