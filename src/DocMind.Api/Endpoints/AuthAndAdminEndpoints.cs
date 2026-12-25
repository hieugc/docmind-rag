using System.Security.Cryptography;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Api.Endpoints;

public static class AuthAndAdminEndpoints
{
    public static void MapAuthAndAdminEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/health", (IOptions<AiOptions> ai, IOptions<EmbeddingOptions> embedding, IOptions<AuthOptions> auth, IReranker reranker) =>
        {
            var effectiveProvider = string.IsNullOrWhiteSpace(ai.Value.ApiKey) ? "Mock" : ai.Value.Provider;
            var resolvedEmb = ResolvedEmbeddingSettings.Resolve(ai.Value, embedding.Value);
            const string storeType = "PostgreSQL+pgvector";
            return Results.Ok(new
            {
                status = "healthy",
                provider = effectiveProvider,
                chatModel = ai.Value.ChatModel,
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

            var rawToken = $"dm_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
            var maxUploadBytes = Math.Clamp(apiOptions.Value.MaxUploadBytes, 1024L, 512L * 1024 * 1024);
            var account = new ProvisionedAccount
            {
                Label = req.Label.Trim(),
                Role = AccountRole.Recruiter,
                InviteTokenHash = AuthTokenService.HashToken(rawToken),
                MaxNotebooks = Math.Clamp(req.MaxNotebooks, 1, 50),
                MaxDocuments = Math.Clamp(req.MaxDocuments, 1, 200),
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
}
