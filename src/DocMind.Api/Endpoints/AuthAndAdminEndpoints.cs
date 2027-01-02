using System.Security.Cryptography;
using System.Text;
using DocMind.Api.Telemetry;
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
            IOptions<ApiOptions> api,
            IWebHostEnvironment environment,
            IReranker reranker,
            IConfiguration configuration,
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
                publicDemoReady = environment.IsProduction()
                    && auth.Value.Mode.Equals("Enforced", StringComparison.OrdinalIgnoreCase)
                    && api.Value.TrustCloudflareHeaders
                    && !string.IsNullOrWhiteSpace(api.Value.EdgeSharedSecret)
                    && Encoding.UTF8.GetByteCount(api.Value.EdgeSharedSecret) >= 32
                    && api.Value.MaxUploadBytes is > 0 and <= 50L * 1024 * 1024,
                rerankEnabled = reranker.IsEnabled,
                otlpEnabled = OtlpTelemetryExtensions.IsOtlpEnabled(configuration)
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
                await store.MarkInviteRedeemedAsync(account.Id, DateTimeOffset.UtcNow, ct);
            }

            var claims = new AuthClaimPayload(
                account.Id, account.TenantId, account.Role.ToString(), account.Label, account.ExpiresAtUtc,
                ComputeIssuedAtUtc(account.TokensNotBeforeUtc));
            var jwt = tokenSvc.CreateSignedToken(claims);

            httpContext.Response.Cookies.Append(AuthItemKeys.CookieName, jwt, BuildSessionCookieOptions(httpContext, env, account.ExpiresAtUtc));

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

            var claims = new AuthClaimPayload(
                account.Id, account.TenantId, account.Role.ToString(), account.Label, account.ExpiresAtUtc,
                ComputeIssuedAtUtc(account.TokensNotBeforeUtc));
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

        app.MapPost("/api/auth/admin/login", async (
            AdminLoginRequest req,
            IOptions<AuthOptions> auth,
            ISystemSettingsProvider settingsProvider,
            AuthTokenService tokenSvc,
            HttpContext httpContext,
            IWebHostEnvironment env,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.AdminKey) || string.IsNullOrWhiteSpace(auth.Value.AdminApiKey))
                return Results.Json(new { error = "Admin key is required.", code = "invalid_credentials" }, statusCode: 401);

            var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(req.AdminKey.Trim()));
            var configuredHash = SHA256.HashData(Encoding.UTF8.GetBytes(auth.Value.AdminApiKey.Trim()));
            if (!CryptographicOperations.FixedTimeEquals(suppliedHash, configuredHash))
                return Results.Json(new { error = "Invalid admin key.", code = "invalid_credentials" }, statusCode: 401);

            var expiresAt = DateTimeOffset.UtcNow.AddHours(24);
            var adminNotBefore = await settingsProvider.GetAdminTokensNotBeforeUtcAsync(ct);
            var claims = new AuthClaimPayload(
                null, auth.Value.DemoTenantId, nameof(AccountRole.Admin), "Admin Workspace", expiresAt,
                ComputeIssuedAtUtc(adminNotBefore));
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

        app.MapPost("/api/auth/logout", async (
            HttpContext httpContext,
            IWebHostEnvironment env,
            IDocumentStore store,
            ISystemSettingsProvider settingsProvider,
            CancellationToken ct) =>
        {
            httpContext.Response.Cookies.Delete(
                AuthItemKeys.CookieName,
                BuildSessionCookieOptions(httpContext, env, DateTimeOffset.UnixEpoch));

            if (httpContext.Items.TryGetValue(AuthItemKeys.AuthSource, out var src)
                && string.Equals(src as string, "SignedToken", StringComparison.Ordinal)
                && httpContext.Items.TryGetValue(AuthItemKeys.Claims, out var rawClaims)
                && rawClaims is AuthClaimPayload claims)
            {
                // Persist server-side token revocation with CancellationToken.None so browser
                // navigation aborting the HTTP connection cannot cancel the DB timestamp bump.
                var revokeAt = DateTimeOffset.UtcNow;
                if (claims.IssuedAtUtc is { } iat && iat >= revokeAt)
                    revokeAt = iat.AddMilliseconds(1);
                if (claims.AccountId is { } accountId)
                {
                    await store.RevokeAccountTokensAsync(accountId, revokeAt, CancellationToken.None);
                }
                else
                {
                    await settingsProvider.RevokeAdminTokensAsync(CancellationToken.None);
                }
            }

            return Results.NoContent();
        });

        app.MapGet("/api/admin/accounts", async (
            IDocumentStore store,
            TimeProvider clock,
            IOptions<IngestionOptions> ingestionOpts,
            ISystemSettingsProvider? settingsProvider = null,
            IAccountUsageStore? usageStore = null,
            CancellationToken ct = default) =>
        {
            var accounts = await store.ListAccountsAsync(ct);
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            var usageByAccount = usageStore is not null
                ? await usageStore.GetAccountSummariesAsync(today, ct)
                : new Dictionary<Guid, AccountUsageSummary>();
            var effectiveSettings = settingsProvider is not null ? await settingsProvider.GetCurrentAsync(ct) : null;
            var systemMaxOcrPagesPerFile = effectiveSettings?.MaxOcrPagesPerFile ?? ingestionOpts.Value.MaxOcrPagesPerFile;
            var systemMaxOcrPagesPerDay = effectiveSettings?.MaxOcrPagesPerDay ?? ingestionOpts.Value.MaxOcrPagesPerDay;
            var defaultMaxTotalOcr = ingestionOpts.Value.DefaultMaxTotalOcrPagesPerAccount;

            return Results.Ok(accounts.Select(a =>
            {
                usageByAccount.TryGetValue(a.Id, out var u);
                var effectiveMaxOcrPagesPerFile = a.MaxOcrPagesPerFile is int acctPerFile
                    ? Math.Min(systemMaxOcrPagesPerFile, acctPerFile)
                    : systemMaxOcrPagesPerFile;
                var effectiveMaxOcrPagesPerDay = a.MaxOcrPagesPerDay is int acctPerDay
                    ? Math.Min(systemMaxOcrPagesPerDay, acctPerDay)
                    : systemMaxOcrPagesPerDay;
                return new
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
                    a.MaxOcrPagesPerFile,
                    systemMaxOcrPagesPerFile,
                    effectiveMaxOcrPagesPerFile,
                    a.MaxOcrPagesPerDay,
                    systemMaxOcrPagesPerDay,
                    effectiveMaxOcrPagesPerDay,
                    maxTotalOcrPages = a.MaxTotalOcrPages ?? defaultMaxTotalOcr,
                    a.TotalOcrPagesUsed,
                    a.RequestsUsedToday,
                    a.QuotaResetAtUtc,
                    a.ExpiresAtUtc,
                    a.IsRevoked,
                    a.InviteRedeemedAtUtc,
                    a.CreatedAtUtc,
                    usage = u is null
                        ? new
                        {
                            ocrPagesToday = 0,
                            ocrApiCallsToday = 0,
                            ocrInputTokensToday = 0L,
                            ocrOutputTokensToday = 0L,
                            chatCallsToday = 0,
                            chatInputTokensToday = 0L,
                            chatOutputTokensToday = 0L,
                            embeddingCallsToday = 0,
                            embeddingTokensToday = 0L,
                            totalOcrApiCalls = 0,
                            totalOcrInputTokens = 0L,
                            totalOcrOutputTokens = 0L,
                            totalChatCalls = 0,
                            totalChatInputTokens = 0L,
                            totalChatOutputTokens = 0L,
                            totalEmbeddingTokens = 0L,
                            ttsCallsToday = 0,
                            ttsCharactersToday = 0L,
                            totalTtsCalls = 0,
                            totalTtsCharacters = 0L
                        }
                        : new
                        {
                            ocrPagesToday = u.OcrPagesToday,
                            ocrApiCallsToday = u.OcrApiCallsToday,
                            ocrInputTokensToday = u.OcrInputTokensToday,
                            ocrOutputTokensToday = u.OcrOutputTokensToday,
                            chatCallsToday = u.ChatCallsToday,
                            chatInputTokensToday = u.ChatInputTokensToday,
                            chatOutputTokensToday = u.ChatOutputTokensToday,
                            embeddingCallsToday = u.EmbeddingCallsToday,
                            embeddingTokensToday = u.EmbeddingTokensToday,
                            totalOcrApiCalls = u.TotalOcrApiCalls,
                            totalOcrInputTokens = u.TotalOcrInputTokens,
                            totalOcrOutputTokens = u.TotalOcrOutputTokens,
                            totalChatCalls = u.TotalChatCalls,
                            totalChatInputTokens = u.TotalChatInputTokens,
                            totalChatOutputTokens = u.TotalChatOutputTokens,
                            totalEmbeddingTokens = u.TotalEmbeddingTokens,
                            ttsCallsToday = u.TtsCallsToday,
                            ttsCharactersToday = u.TtsCharactersToday,
                            totalTtsCalls = u.TotalTtsCalls,
                            totalTtsCharacters = u.TotalTtsCharacters
                        }
                };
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
            if (req.MaxOcrPagesPerFile is < 0 || req.MaxOcrPagesPerDay is < 0 || req.MaxTotalOcrPages is < 0)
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
            var targetTenantId = req.TenantId is Guid explicitTenant && explicitTenant != Guid.Empty
                ? explicitTenant
                : Guid.NewGuid();
            var role = Enum.IsDefined(req.Role) ? req.Role : AccountRole.Recruiter;
            var account = new ProvisionedAccount
            {
                Label = req.Label.Trim(),
                Email = normalizedEmail,
                PasswordHash = passwordHash,
                Role = role,
                TenantId = targetTenantId,
                InviteTokenHash = AuthTokenService.HashToken(rawToken),
                MaxNotebooks = Math.Clamp(req.MaxNotebooks, 1, 50),
                MaxDocuments = maxDocuments,
                MaxFileSizeBytes = Math.Clamp(req.MaxFileSizeBytes, 1024, maxUploadBytes),
                MaxRequestsPerDay = Math.Clamp(req.MaxRequestsPerDay, 1, 1000),
                MaxOcrPagesPerFile = req.MaxOcrPagesPerFile,
                MaxOcrPagesPerDay = req.MaxOcrPagesPerDay,
                MaxTotalOcrPages = req.MaxTotalOcrPages,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(Math.Clamp(req.TtlHours, 1, 24 * 30))
            };

            if (httpContext.RequestServices.GetService<ITenantPolicyStore>() is { } tenantStore)
                await tenantStore.EnsureTenantAsync(account.TenantId, account.Label, ct);
            await store.SaveAccountAsync(account, ct);

            if (req.SeedSampleDocs)
            {
                var sampleDir = EndpointHelpers.ResolveSampleDocsDirectory(env);
                if (sampleDir is not null)
                {
                    // Seed inside an isolated child DI scope instead of mutating HttpContext.Items in place.
                    var scopeFactory = httpContext.RequestServices.GetRequiredService<IServiceScopeFactory>();
                    await using var childScope = scopeFactory.CreateAsyncScope();
                    var sp = childScope.ServiceProvider;
                    sp.GetRequiredService<MutableTenantContext>().Set(
                        account.TenantId,
                        account.Id,
                        account.Role.ToString(),
                        isAuthenticated: true,
                        ownerUserId: account.Id.ToString("D"));
                    var scopedStore = sp.GetRequiredService<IDocumentStore>();
                    var scopedIngestion = sp.GetRequiredService<DocumentIngestionService>();
                    var nb = await scopedStore.EnsureDefaultNotebookAsync(ct);
                    foreach (var path in Directory.GetFiles(sampleDir, "*.md"))
                    {
                        await using var fs = File.OpenRead(path);
                        await scopedIngestion.IngestAsync(fs, Path.GetFileName(path), "text/markdown", fs.Length, nb.Id, ct);
                    }
                }
            }

            return Results.Created($"/api/admin/accounts/{account.Id}", new
            {
                account.Id,
                account.Label,
                role = account.Role.ToString(),
                email = account.Email,
                hasPassword = !string.IsNullOrEmpty(account.PasswordHash),
                account.TenantId,
                inviteToken = rawToken,
                account.MaxNotebooks,
                account.MaxDocuments,
                account.MaxFileSizeBytes,
                account.MaxRequestsPerDay,
                account.MaxOcrPagesPerFile,
                account.MaxOcrPagesPerDay,
                account.MaxTotalOcrPages,
                account.TotalOcrPagesUsed,
                account.ExpiresAtUtc
            });
        });

        app.MapPatch("/api/admin/accounts/{id:guid}", async (
            Guid id,
            UpdateAccountRequest req,
            IDocumentStore store,
            CancellationToken ct) =>
        {
            var existing = await store.GetAccountByIdAsync(id, ct);
            if (existing is null) return Results.NotFound();

            if (req.MaxOcrPagesPerFile is < 0 || req.MaxOcrPagesPerDay is < 0 || req.MaxTotalOcrPages is < 0
                || req.MaxDocuments is <= 0 || req.MaxRequestsPerDay is <= 0)
            {
                return Results.BadRequest(new { error = "Account quota limits are out of range." });
            }

            var now = DateTimeOffset.UtcNow;
            DateTimeOffset? nextExpires = null;
            if (req.ExpiresAtUtc is DateTimeOffset exactExpires)
                nextExpires = exactExpires;
            else if (req.ExtendHours is int extendHours && extendHours > 0)
            {
                var baseTime = existing.ExpiresAtUtc > now ? existing.ExpiresAtUtc : now;
                nextExpires = baseTime.AddHours(Math.Clamp(extendHours, 1, 24 * 365));
            }

            var patch = new AccountPatch(
                IsRevoked: req.IsRevoked,
                ExpiresAtUtc: nextExpires,
                MaxDocuments: req.MaxDocuments is int maxDocs ? Math.Clamp(maxDocs, 1, 1000) : null,
                MaxRequestsPerDay: req.MaxRequestsPerDay is int maxReqs ? Math.Clamp(maxReqs, 1, 1000) : null,
                HasMaxOcrPagesPerFile: req.MaxOcrPagesPerFile.HasValue,
                MaxOcrPagesPerFile: req.MaxOcrPagesPerFile,
                HasMaxOcrPagesPerDay: req.MaxOcrPagesPerDay.HasValue,
                MaxOcrPagesPerDay: req.MaxOcrPagesPerDay,
                HasMaxTotalOcrPages: req.MaxTotalOcrPages.HasValue,
                MaxTotalOcrPages: req.MaxTotalOcrPages);

            var account = await store.PatchAccountAsync(id, patch, ct);
            if (account is null) return Results.NotFound();

            return Results.Ok(new
            {
                account.Id,
                account.IsRevoked,
                account.ExpiresAtUtc,
                account.MaxDocuments,
                account.MaxRequestsPerDay,
                account.MaxOcrPagesPerFile,
                account.MaxOcrPagesPerDay,
                account.MaxTotalOcrPages,
                account.TotalOcrPagesUsed
            });
        });

        app.MapPost("/api/admin/accounts/{id:guid}/revoke", async (Guid id, IDocumentStore store, CancellationToken ct) =>
        {
            var account = await store.PatchAccountAsync(id, new AccountPatch(IsRevoked: true), ct);
            if (account is null) return Results.NotFound();
            return Results.Ok(new { account.Id, account.IsRevoked });
        });

        app.MapDelete("/api/admin/accounts/{id:guid}/data", async (
            Guid id,
            IAccountLifecycleStore lifecycleStore,
            IObjectStorage objects,
            IOcrPageStorage pageStorage,
            IOptions<AuthOptions> auth,
            bool revoke = false,
            CancellationToken ct = default) =>
        {
            try
            {
                var result = await lifecycleStore.PurgeRecruiterTenantDataAsync(
                    id,
                    auth.Value.DemoTenantId,
                    revokeAccount: revoke,
                    ct: ct);
                if (result is null) return Results.NotFound();

                await AccountPurgeStorage.DeleteAsync(result, objects, pageStorage, lifecycleStore, ct);

                return Results.Ok(new
                {
                    accountId = result.AccountId,
                    tenantId = result.TenantId,
                    deletedDocuments = result.DeletedDocuments,
                    deletedNotebooks = result.DeletedNotebooks,
                    deletedSessions = result.DeletedSessions,
                    revoked = result.Revoked
                });
            }
            catch (ProtectedAccountPurgeException ex)
            {
                return Results.Conflict(new { error = ex.Message, code = "cannot_purge_protected_account" });
            }
        });

        app.MapGet("/api/admin/tenants/{tenantId:guid}", async (
            Guid tenantId,
            ITenantPolicyStore tenantStore,
            CancellationToken ct) =>
        {
            var tenant = await tenantStore.GetTenantAsync(tenantId, ct);
            return tenant is null ? Results.NotFound() : Results.Ok(tenant);
        });

        app.MapPut("/api/admin/tenants/{tenantId:guid}", async (
            Guid tenantId,
            UpdateTenantPolicyRequest req,
            ITenantPolicyStore tenantStore,
            IAdminAuditStore auditStore,
            ITenantContext actor,
            CancellationToken ct) =>
        {
            try
            {
                var existing = await tenantStore.EnsureTenantAsync(tenantId, req.Name, ct);
                string? normalizedPrompt = existing.DefaultAgentPrompt;
                if (req.DefaultAgentPrompt is not null)
                    (normalizedPrompt, _) = PromptComposer.NormalizeAndHash(req.DefaultAgentPrompt);

                var updated = await tenantStore.UpsertTenantAsync(new Tenant
                {
                    Id = tenantId,
                    Name = string.IsNullOrWhiteSpace(req.Name) ? existing.Name : req.Name.Trim(),
                    DefaultAgentPrompt = normalizedPrompt,
                    LowOcrQualityAction = req.LowOcrQualityAction ?? existing.LowOcrQualityAction,
                    RequireExplicitDocuments = req.RequireExplicitDocuments ?? existing.RequireExplicitDocuments,
                    MaxDailySpendUsd = req.MaxDailySpendUsd ?? existing.MaxDailySpendUsd,
                    MaxOcrCallsPerDay = req.MaxOcrCallsPerDay ?? existing.MaxOcrCallsPerDay,
                    SigningKeyRef = req.SigningKeyRef is not null ? (string.IsNullOrWhiteSpace(req.SigningKeyRef) ? null : req.SigningKeyRef.Trim()) : existing.SigningKeyRef,
                    CreatedAtUtc = existing.CreatedAtUtc
                }, ct);

                await auditStore.RecordAuditEventAsync(new AdminAuditEvent
                {
                    ActorAccountId = actor.AccountId,
                    ActorLabel = actor.Role,
                    TargetTenantId = tenantId,
                    TargetOwnerUserId = AccessOwnership.SystemOwner,
                    Action = "tenant_policy_updated"
                }, ct);

                return Results.Ok(updated);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message, code = "invalid_tenant_policy" });
            }
        });

        app.MapGet("/api/admin/audit-events", async (
            Guid? tenantId,
            Guid? documentId,
            int? limit,
            IAdminAuditStore auditStore,
            CancellationToken ct) =>
        {
            var events = await auditStore.ListAuditEventsAsync(tenantId, documentId, limit ?? 100, ct);
            return Results.Ok(events);
        });
    }

    private static DateTimeOffset ComputeIssuedAtUtc(DateTimeOffset? existingNotBeforeUtc)
    {
        var now = DateTimeOffset.UtcNow;
        return existingNotBeforeUtc is { } nbf && nbf >= now ? nbf.AddMilliseconds(1) : now;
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
