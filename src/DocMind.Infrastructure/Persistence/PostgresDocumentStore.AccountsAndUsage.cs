using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore
{
    public async Task<bool> TryReservePageAsync(DateOnly utcDay, int pageLimit, CancellationToken ct = default)
    {
        if (pageLimit <= 0) return false;
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ocr_daily_usage ("TenantId", "UtcDay", "PagesUsed", "OcrCallsUsed")
            VALUES ({tenantContext.TenantId}, {utcDay}, 1, 0)
            ON CONFLICT ("TenantId", "UtcDay") DO UPDATE
                SET "PagesUsed" = ocr_daily_usage."PagesUsed" + 1
                WHERE ocr_daily_usage."PagesUsed" < {pageLimit}
            """, ct) == 1;
    }

    public async Task<bool> TryReservePhysicalPageAsync(DateOnly utcDay, int pageLimit, int? accountTotalPageLimit, CancellationToken ct = default)
    {
        if (pageLimit <= 0) return false;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await TryReservePageAsync(utcDay, pageLimit, ct))
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        var acctOrNull = OcrIngestionScope.CurrentAccountId ?? tenantContext.AccountId;
        if (acctOrNull is Guid accountId)
        {
            if (accountTotalPageLimit is int totalCap)
            {
                if (totalCap <= 0)
                {
                    await tx.RollbackAsync(ct);
                    throw new AccountTotalOcrQuotaException(totalCap);
                }
                var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE provisioned_accounts
                    SET "TotalOcrPagesUsed" = "TotalOcrPagesUsed" + 1
                    WHERE "Id" = {accountId} AND "TotalOcrPagesUsed" < {totalCap}
                    """, ct);
                if (rows != 1)
                {
                    await tx.RollbackAsync(ct);
                    throw new AccountTotalOcrQuotaException(totalCap);
                }
            }
            else
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE provisioned_accounts
                    SET "TotalOcrPagesUsed" = "TotalOcrPagesUsed" + 1
                    WHERE "Id" = {accountId}
                    """, ct);
            }
        }

        var scopeId = acctOrNull ?? tenantContext.TenantId;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO account_daily_usage (
                "ScopeId", "AccountId", "TenantId", "UtcDay",
                "OcrPagesReserved", "OcrApiCalls", "OcrInputTokens", "OcrOutputTokens",
                "ChatCalls", "ChatInputTokens", "ChatOutputTokens",
                "EmbeddingCalls", "EmbeddingTokens")
            VALUES (
                {scopeId}, {acctOrNull}, {tenantContext.TenantId}, {utcDay},
                1, 0, 0, 0,
                0, 0, 0,
                0, 0)
            ON CONFLICT ("ScopeId", "UtcDay") DO UPDATE
                SET "OcrPagesReserved" = account_daily_usage."OcrPagesReserved" + 1
            """, ct);

        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> TryReserveOcrApiCallAsync(DateOnly utcDay, int dailyCallLimit, CancellationToken ct = default)
    {
        if (dailyCallLimit <= 0) return false;
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ocr_daily_usage ("TenantId", "UtcDay", "PagesUsed", "OcrCallsUsed")
            VALUES ({tenantContext.TenantId}, {utcDay}, 0, 1)
            ON CONFLICT ("TenantId", "UtcDay") DO UPDATE
                SET "OcrCallsUsed" = ocr_daily_usage."OcrCallsUsed" + 1
                WHERE ocr_daily_usage."OcrCallsUsed" < {dailyCallLimit}
            """, ct) == 1;
    }

    public async Task RecordUsageAsync(
        Guid tenantId,
        Guid? accountId,
        DateOnly utcDay,
        AiUsageCategory category,
        long inputTokens,
        long outputTokens,
        CancellationToken ct = default)
    {
        var scopeId = accountId ?? tenantId;
        var inTok = Math.Max(0L, inputTokens);
        var outTok = Math.Max(0L, outputTokens);
        var ocrCalls = category == AiUsageCategory.Ocr ? 1 : 0;
        var ocrIn = category == AiUsageCategory.Ocr ? inTok : 0L;
        var ocrOut = category == AiUsageCategory.Ocr ? outTok : 0L;
        var chatCalls = category == AiUsageCategory.Chat ? 1 : 0;
        var chatIn = category == AiUsageCategory.Chat ? inTok : 0L;
        var chatOut = category == AiUsageCategory.Chat ? outTok : 0L;
        var embCalls = category == AiUsageCategory.Embedding ? 1 : 0;
        var embTok = category == AiUsageCategory.Embedding ? inTok : 0L;
        var ttsCalls = category == AiUsageCategory.Tts ? 1 : 0;
        var ttsChars = category == AiUsageCategory.Tts ? inTok : 0L;

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO account_daily_usage (
                "ScopeId", "AccountId", "TenantId", "UtcDay",
                "OcrPagesReserved", "OcrApiCalls", "OcrInputTokens", "OcrOutputTokens",
                "ChatCalls", "ChatInputTokens", "ChatOutputTokens",
                "EmbeddingCalls", "EmbeddingTokens",
                "TtsCalls", "TtsCharacters")
            VALUES (
                {scopeId}, {accountId}, {tenantId}, {utcDay},
                0, {ocrCalls}, {ocrIn}, {ocrOut},
                {chatCalls}, {chatIn}, {chatOut},
                {embCalls}, {embTok},
                {ttsCalls}, {ttsChars})
            ON CONFLICT ("ScopeId", "UtcDay") DO UPDATE
                SET "OcrApiCalls" = account_daily_usage."OcrApiCalls" + {ocrCalls},
                    "OcrInputTokens" = account_daily_usage."OcrInputTokens" + {ocrIn},
                    "OcrOutputTokens" = account_daily_usage."OcrOutputTokens" + {ocrOut},
                    "ChatCalls" = account_daily_usage."ChatCalls" + {chatCalls},
                    "ChatInputTokens" = account_daily_usage."ChatInputTokens" + {chatIn},
                    "ChatOutputTokens" = account_daily_usage."ChatOutputTokens" + {chatOut},
                    "EmbeddingCalls" = account_daily_usage."EmbeddingCalls" + {embCalls},
                    "EmbeddingTokens" = account_daily_usage."EmbeddingTokens" + {embTok},
                    "TtsCalls" = account_daily_usage."TtsCalls" + {ttsCalls},
                    "TtsCharacters" = account_daily_usage."TtsCharacters" + {ttsChars}
            """, ct);
    }

    public async Task<IReadOnlyDictionary<Guid, AccountUsageSummary>> GetAccountSummariesAsync(DateOnly utcDay, CancellationToken ct = default)
    {
        var rows = await db.Set<AccountDailyUsage>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(u => u.AccountId != null)
            .GroupBy(u => u.AccountId!.Value)
            .Select(g => new
            {
                AccountId = g.Key,
                OcrPagesToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.OcrPagesReserved),
                OcrApiCallsToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.OcrApiCalls),
                OcrInputTokensToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.OcrInputTokens),
                OcrOutputTokensToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.OcrOutputTokens),
                ChatCallsToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.ChatCalls),
                ChatInputTokensToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.ChatInputTokens),
                ChatOutputTokensToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.ChatOutputTokens),
                EmbeddingCallsToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.EmbeddingCalls),
                EmbeddingTokensToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.EmbeddingTokens),
                TotalOcrApiCalls = g.Sum(x => x.OcrApiCalls),
                TotalOcrInputTokens = g.Sum(x => x.OcrInputTokens),
                TotalOcrOutputTokens = g.Sum(x => x.OcrOutputTokens),
                TotalChatCalls = g.Sum(x => x.ChatCalls),
                TotalChatInputTokens = g.Sum(x => x.ChatInputTokens),
                TotalChatOutputTokens = g.Sum(x => x.ChatOutputTokens),
                TotalEmbeddingTokens = g.Sum(x => x.EmbeddingTokens),
                TtsCallsToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.TtsCalls),
                TtsCharactersToday = g.Where(x => x.UtcDay == utcDay).Sum(x => x.TtsCharacters),
                TotalTtsCalls = g.Sum(x => x.TtsCalls),
                TotalTtsCharacters = g.Sum(x => x.TtsCharacters)
            })
            .ToListAsync(ct);

        return rows.ToDictionary(
            r => r.AccountId,
            r => new AccountUsageSummary(
                r.OcrPagesToday,
                r.OcrApiCallsToday,
                r.OcrInputTokensToday,
                r.OcrOutputTokensToday,
                r.ChatCallsToday,
                r.ChatInputTokensToday,
                r.ChatOutputTokensToday,
                r.EmbeddingCallsToday,
                r.EmbeddingTokensToday,
                r.TotalOcrApiCalls,
                r.TotalOcrInputTokens,
                r.TotalOcrOutputTokens,
                r.TotalChatCalls,
                r.TotalChatInputTokens,
                r.TotalChatOutputTokens,
                r.TotalEmbeddingTokens,
                r.TtsCallsToday,
                r.TtsCharactersToday,
                r.TotalTtsCalls,
                r.TotalTtsCharacters));
    }

    public async Task SaveAccountAsync(ProvisionedAccount account, CancellationToken ct = default)
    {
        // Update only configuration and lifecycle columns so concurrent quota increments are never clobbered.
        var updated = await db.ProvisionedAccounts
            .Where(a => a.Id == account.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.Label, account.Label)
                .SetProperty(a => a.Email, account.Email)
                .SetProperty(a => a.PasswordHash, account.PasswordHash)
                .SetProperty(a => a.InviteTokenHash, account.InviteTokenHash)
                .SetProperty(a => a.InviteRedeemedAtUtc, account.InviteRedeemedAtUtc)
                .SetProperty(a => a.MaxNotebooks, account.MaxNotebooks)
                .SetProperty(a => a.MaxDocuments, account.MaxDocuments)
                .SetProperty(a => a.MaxFileSizeBytes, account.MaxFileSizeBytes)
                .SetProperty(a => a.MaxRequestsPerDay, account.MaxRequestsPerDay)
                .SetProperty(a => a.MaxOcrPagesPerFile, account.MaxOcrPagesPerFile)
                .SetProperty(a => a.MaxOcrPagesPerDay, account.MaxOcrPagesPerDay)
                .SetProperty(a => a.MaxTotalOcrPages, account.MaxTotalOcrPages)
                .SetProperty(a => a.ExpiresAtUtc, account.ExpiresAtUtc)
                .SetProperty(a => a.IsRevoked, account.IsRevoked), ct);
        if (updated > 0) return;

        db.ProvisionedAccounts.Add(account);
        await db.SaveChangesAsync(ct);
    }

    public Task<ProvisionedAccount?> GetAccountByIdAsync(Guid accountId, CancellationToken ct = default)
        => db.ProvisionedAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct);

    public Task<ProvisionedAccount?> GetAccountByTokenHashAsync(string tokenHash, CancellationToken ct = default)
        => db.ProvisionedAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.InviteTokenHash == tokenHash, ct);

    public async Task<bool> MarkInviteRedeemedAsync(Guid accountId, DateTimeOffset redeemedAtUtc, CancellationToken ct = default)
        => await db.ProvisionedAccounts
            .Where(a => a.Id == accountId && a.InviteRedeemedAtUtc == null && !a.IsRevoked)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.InviteRedeemedAtUtc, redeemedAtUtc), ct) > 0;

    public async Task<ProvisionedAccount?> PatchAccountAsync(Guid accountId, AccountPatch patch, CancellationToken ct = default)
    {
        var hasChanges = patch.IsRevoked.HasValue
            || patch.ExpiresAtUtc.HasValue
            || patch.MaxDocuments.HasValue
            || patch.MaxRequestsPerDay.HasValue
            || patch.HasMaxOcrPagesPerFile
            || patch.HasMaxOcrPagesPerDay
            || patch.HasMaxTotalOcrPages;
        if (!hasChanges)
            return await GetAccountByIdAsync(accountId, ct);

        var updated = await db.ProvisionedAccounts
            .Where(a => a.Id == accountId)
            .ExecuteUpdateAsync(s =>
            {
                if (patch.IsRevoked is bool revoked)
                    s.SetProperty(a => a.IsRevoked, revoked);
                if (patch.ExpiresAtUtc is DateTimeOffset expiresAtUtc)
                    s.SetProperty(a => a.ExpiresAtUtc, expiresAtUtc);
                if (patch.MaxDocuments is int maxDocuments)
                    s.SetProperty(a => a.MaxDocuments, maxDocuments);
                if (patch.MaxRequestsPerDay is int maxRequestsPerDay)
                    s.SetProperty(a => a.MaxRequestsPerDay, maxRequestsPerDay);
                if (patch.HasMaxOcrPagesPerFile)
                    s.SetProperty(a => a.MaxOcrPagesPerFile, patch.MaxOcrPagesPerFile);
                if (patch.HasMaxOcrPagesPerDay)
                    s.SetProperty(a => a.MaxOcrPagesPerDay, patch.MaxOcrPagesPerDay);
                if (patch.HasMaxTotalOcrPages)
                    s.SetProperty(a => a.MaxTotalOcrPages, patch.MaxTotalOcrPages);
            }, ct);
        return updated == 0 ? null : await GetAccountByIdAsync(accountId, ct);
    }

    public Task<ProvisionedAccount?> GetAccountByEmailAsync(string normalizedEmail, CancellationToken ct = default)
        => db.ProvisionedAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Email == normalizedEmail, ct);

    public async Task<IReadOnlyList<ProvisionedAccount>> ListAccountsAsync(CancellationToken ct = default)
        => await db.ProvisionedAccounts.AsNoTracking().OrderByDescending(a => a.CreatedAtUtc).Take(MaxListResults).ToListAsync(ct);

    public async Task<DateTimeOffset?> RevokeAccountTokensAsync(Guid accountId, DateTimeOffset notBeforeUtc, CancellationToken ct = default)
    {
        var updated = await db.ProvisionedAccounts
            .Where(a => a.Id == accountId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.TokensNotBeforeUtc, notBeforeUtc), ct);
        return updated > 0 ? notBeforeUtc : null;
    }

    public async Task<QuotaCheckResult> TryConsumeAccountRequestAsync(Guid accountId, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var nextReset = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);

        await db.ProvisionedAccounts
            .Where(a => a.Id == accountId && a.QuotaResetAtUtc <= now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.RequestsUsedToday, 0)
                .SetProperty(a => a.QuotaResetAtUtc, nextReset), ct);

        var updated = await db.ProvisionedAccounts
            .Where(a => a.Id == accountId && !a.IsRevoked && a.ExpiresAtUtc > now && a.RequestsUsedToday < a.MaxRequestsPerDay)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.RequestsUsedToday, a => a.RequestsUsedToday + 1), ct);

        var acct = await db.ProvisionedAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (acct is null || acct.IsRevoked)
            return new QuotaCheckResult(false, "account_revoked");
        if (acct.ExpiresAtUtc <= now)
            return new QuotaCheckResult(false, "account_expired", ExpiresAtUtc: acct.ExpiresAtUtc);
        if (updated == 0)
            return new QuotaCheckResult(false, "quota_exceeded", 0, acct.MaxRequestsPerDay, acct.QuotaResetAtUtc, acct.ExpiresAtUtc);

        return new QuotaCheckResult(
            true,
            RemainingToday: Math.Max(0, acct.MaxRequestsPerDay - acct.RequestsUsedToday),
            MaxRequestsPerDay: acct.MaxRequestsPerDay,
            ResetAtUtc: acct.QuotaResetAtUtc,
            ExpiresAtUtc: acct.ExpiresAtUtc);
    }

    public async Task<IReadOnlyList<Guid>> ListExpiredRecruiterAccountIdsForPurgeAsync(
        DateTimeOffset expiredBeforeUtc,
        Guid protectedDemoTenantId,
        CancellationToken ct = default)
        => await db.ProvisionedAccounts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(a => a.Role == AccountRole.Recruiter
                && a.TenantId != protectedDemoTenantId
                && a.ExpiresAtUtc <= expiredBeforeUtc
                && (!a.IsRevoked
                    || db.Notebooks.Any(n => n.TenantId == a.TenantId)
                    || db.Documents.Any(d => d.TenantId == a.TenantId)
                    || db.Notes.Any(n => n.TenantId == a.TenantId)
                    || db.StudioArtifacts.Any(s => s.TenantId == a.TenantId)
                    || db.ChatSessions.Any(s => s.TenantId == a.TenantId)
                    || db.ChatMessages.Any(m => m.TenantId == a.TenantId)
                    || db.EvalRuns.Any(e => e.TenantId == a.TenantId)
                    || db.IngestionJobs.Any(j => j.TenantId == a.TenantId)
                    || db.Set<ObjectDeletionIntent>().Any(o => o.TenantId == a.TenantId)
                    || db.OcrCacheEntries.Any(c => c.TenantId == a.TenantId)
                    || db.EmbeddingCacheEntries.Any(c => c.TenantId == a.TenantId)))
            .OrderBy(a => a.ExpiresAtUtc)
            .Take(MaxListResults)
            .Select(a => a.Id)
            .ToListAsync(ct);

    public async Task CompletePurgeStorageAsync(AccountDataPurgeResult purge, CancellationToken ct = default)
    {
        if (purge.SoleTenantOwner)
        {
            await db.Set<ObjectDeletionIntent>().IgnoreQueryFilters()
                .Where(i => i.TenantId == purge.TenantId)
                .ExecuteDeleteAsync(ct);
            return;
        }

        if (purge.PurgedDocumentIds.Count == 0) return;
        await db.Set<ObjectDeletionIntent>().IgnoreQueryFilters()
            .Where(i => i.TenantId == purge.TenantId && purge.PurgedDocumentIds.Contains(i.DocumentId))
            .ExecuteDeleteAsync(ct);
    }

    public async Task<AccountDataPurgeResult?> PurgeRecruiterTenantDataAsync(
        Guid accountId,
        Guid protectedDemoTenantId,
        bool revokeAccount,
        DateTimeOffset? expiredBeforeUtc = null,
        CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Serialize against +TTL and recheck the same cutoff used by the scan.
        var account = await db.ProvisionedAccounts
            .FromSql($"SELECT * FROM provisioned_accounts WHERE \"Id\" = {accountId} FOR UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);
        if (account is null || account.ExpiresAtUtc > expiredBeforeUtc) return null;

        if (account.Role != AccountRole.Recruiter || account.TenantId == protectedDemoTenantId)
            throw new ProtectedAccountPurgeException(accountId);

        var tenantId = account.TenantId;
        var ownerKey = account.Id.ToString("D");
        var hasSiblingAccounts = await db.ProvisionedAccounts.AsNoTracking()
            .AnyAsync(a => a.TenantId == tenantId && a.Id != account.Id, ct);
        var hasSharedCatalog = await db.Documents.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(d => d.TenantId == tenantId && d.Visibility == DocumentVisibility.TenantShared, ct);
        var soleTenantOwner = !hasSiblingAccounts && !hasSharedCatalog;

        // Scope purge to (TenantId, OwnerUserId, PrivateOwnerOnly) when multiple accounts or TenantShared catalogs
        // share TenantId, so expiring one user never wipes out sibling users or shared host catalogs.
        var targetDocIds = soleTenantOwner
            ? await db.Documents.IgnoreQueryFilters()
                .Where(d => d.TenantId == tenantId)
                .Select(d => d.Id)
                .ToListAsync(ct)
            : await db.Documents.IgnoreQueryFilters()
                .Where(d => d.TenantId == tenantId
                    && d.OwnerUserId == ownerKey
                    && d.Visibility == DocumentVisibility.PrivateOwnerOnly)
                .Select(d => d.Id)
                .ToListAsync(ct);

        foreach (var docId in targetDocIds)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO object_deletion_intents ("TenantId", "DocumentId", "CreatedAtUtc")
                VALUES ({tenantId}, {docId}, clock_timestamp())
                ON CONFLICT ("TenantId", "DocumentId") DO NOTHING
                """, ct);
        }
        if (expiredBeforeUtc.HasValue && soleTenantOwner)
        {
            // Only an expired account that is the sole owner of its tenant may retry a tenant-wide object delete.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO object_deletion_intents ("TenantId", "DocumentId", "CreatedAtUtc")
                VALUES ({tenantId}, {Guid.Empty}, clock_timestamp())
                ON CONFLICT ("TenantId", "DocumentId") DO NOTHING
                """, ct);
        }
        var purgedDocumentIds = targetDocIds.Count > 0
            ? targetDocIds
            : (soleTenantOwner
                ? await db.Set<ObjectDeletionIntent>().IgnoreQueryFilters()
                    .Where(i => i.TenantId == tenantId && i.DocumentId != Guid.Empty)
                    .Select(i => i.DocumentId)
                    .ToListAsync(ct)
                : []);

        // Delete child/FK-constrained rows for the target documents in bottom-up order while keeping
        // the ProvisionedAccount row, sibling users, TenantShared catalogs, and numeric usage counters intact.
        if (targetDocIds.Count > 0)
        {
            await db.Chunks.IgnoreQueryFilters()
                .Where(c => c.TenantId == tenantId && targetDocIds.Contains(c.DocumentId))
                .ExecuteDeleteAsync(ct);

            await db.Nodes.IgnoreQueryFilters()
                .Where(n => n.TenantId == tenantId && targetDocIds.Contains(n.DocumentId) && n.ParentId != null)
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.ParentId, (Guid?)null), ct);
            await db.Nodes.IgnoreQueryFilters()
                .Where(n => n.TenantId == tenantId && targetDocIds.Contains(n.DocumentId))
                .ExecuteDeleteAsync(ct);

            var targetSheetIds = await db.Sheets.IgnoreQueryFilters()
                .Where(sh => sh.TenantId == tenantId && targetDocIds.Contains(sh.DocumentId))
                .Select(sh => sh.Id)
                .ToListAsync(ct);
            if (targetSheetIds.Count > 0)
            {
                await db.SheetRows.IgnoreQueryFilters()
                    .Where(r => r.TenantId == tenantId && targetSheetIds.Contains(r.SheetId))
                    .ExecuteDeleteAsync(ct);
                await db.Sheets.IgnoreQueryFilters()
                    .Where(sh => sh.TenantId == tenantId && targetSheetIds.Contains(sh.Id))
                    .ExecuteDeleteAsync(ct);
            }
        }

        var deletedDocuments = targetDocIds.Count == 0
            ? 0
            : await db.Documents.IgnoreQueryFilters()
                .Where(d => d.TenantId == tenantId && targetDocIds.Contains(d.Id))
                .ExecuteDeleteAsync(ct);

        var deletedNotebooks = soleTenantOwner
            ? await db.Notebooks.IgnoreQueryFilters().Where(n => n.TenantId == tenantId).ExecuteDeleteAsync(ct)
            : await db.Notebooks.IgnoreQueryFilters()
                .Where(n => n.TenantId == tenantId && n.OwnerUserId == ownerKey && n.Visibility == DocumentVisibility.PrivateOwnerOnly)
                .ExecuteDeleteAsync(ct);

        var targetSessionIds = soleTenantOwner
            ? await db.ChatSessions.IgnoreQueryFilters().Where(s => s.TenantId == tenantId).Select(s => s.Id).ToListAsync(ct)
            : await db.ChatSessions.IgnoreQueryFilters()
                .Where(s => s.TenantId == tenantId && s.OwnerUserId == ownerKey && s.Visibility == DocumentVisibility.PrivateOwnerOnly)
                .Select(s => s.Id).ToListAsync(ct);

        if (soleTenantOwner)
        {
            await db.StudioArtifacts.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
            await db.Notes.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
            await db.IngestionJobs.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
            await db.ChatMessages.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
            await db.EvalRuns.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
            await db.OcrCacheEntries.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
            await db.EmbeddingCacheEntries.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(ct);
        }
        else
        {
            await db.StudioArtifacts.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId && x.OwnerUserId == ownerKey && x.Visibility == DocumentVisibility.PrivateOwnerOnly)
                .ExecuteDeleteAsync(ct);
            await db.Notes.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId && x.OwnerUserId == ownerKey && x.Visibility == DocumentVisibility.PrivateOwnerOnly)
                .ExecuteDeleteAsync(ct);
            await db.IngestionJobs.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId && x.OwnerUserId == ownerKey && x.Visibility == DocumentVisibility.PrivateOwnerOnly)
                .ExecuteDeleteAsync(ct);
            if (targetSessionIds.Count > 0)
            {
                await db.ChatMessages.IgnoreQueryFilters()
                    .Where(x => x.TenantId == tenantId && targetSessionIds.Contains(x.SessionId))
                    .ExecuteDeleteAsync(ct);
            }
            await db.OcrCacheEntries.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId && x.CacheOwnerKey == ownerKey)
                .ExecuteDeleteAsync(ct);
        }

        // Erase raw customer text from ocr_corrections while preserving anonymized defect metrics.
        await db.OcrCorrections.IgnoreQueryFilters()
            .Where(c => c.TenantId == tenantId && (soleTenantOwner || c.OwnerUserId == ownerKey))
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.OriginalText, (string?)null)
                .SetProperty(c => c.CorrectedText, (string?)null), ct);

        var deletedSessions = targetSessionIds.Count == 0
            ? 0
            : await db.ChatSessions.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId && targetSessionIds.Contains(x.Id))
                .ExecuteDeleteAsync(ct);

        var revokedNow = account.IsRevoked;
        if (revokeAccount && !account.IsRevoked)
        {
            await db.ProvisionedAccounts
                .Where(a => a.Id == accountId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsRevoked, true), ct);
            revokedNow = true;
        }

        await tx.CommitAsync(ct);
        if (soleTenantOwner) audioCache?.EvictTenant(tenantId);
        else audioCache?.EvictOwner(tenantId, ownerKey);

        return new AccountDataPurgeResult(
            account.Id,
            tenantId,
            deletedDocuments,
            deletedNotebooks,
            deletedSessions,
            purgedDocumentIds,
            revokedNow,
            soleTenantOwner);
    }
}
