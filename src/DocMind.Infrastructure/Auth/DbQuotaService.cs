using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Auth;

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
        {
            var result = await store.TryConsumeAccountRequestAsync(accountId, ct);
            if (!result.Allowed)
                DocMind.Application.Services.DocMindTelemetry.QuotaRejected.Add(1);
            return result;
        }

        if (authOptions.Value.Mode.Equals("DemoBypass", StringComparison.OrdinalIgnoreCase)
            || tenantContext.IsAdmin
            || tenantContext.IsAuthenticated)
        {
            return new QuotaCheckResult(true, RemainingToday: int.MaxValue, MaxRequestsPerDay: int.MaxValue);
        }

        DocMind.Application.Services.DocMindTelemetry.QuotaRejected.Add(1);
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

            var effectiveMaxPerFile = acct.MaxOcrPagesPerFile is int acctPerFile
                ? Math.Min(defaultMaxPerFile, acctPerFile)
                : defaultMaxPerFile;
            var effectiveMaxPerDay = acct.MaxOcrPagesPerDay is int acctPerDay
                ? Math.Min(defaultMaxPerDay, acctPerDay)
                : defaultMaxPerDay;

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
                MaxOcrPagesPerFile: effectiveMaxPerFile,
                MaxOcrPagesPerDay: effectiveMaxPerDay,
                SystemMaxOcrPagesPerFile: defaultMaxPerFile,
                AccountMaxOcrPagesPerFile: acct.MaxOcrPagesPerFile,
                SystemMaxOcrPagesPerDay: defaultMaxPerDay,
                AccountMaxOcrPagesPerDay: acct.MaxOcrPagesPerDay);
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
            MaxOcrPagesPerDay: defaultMaxPerDay,
            SystemMaxOcrPagesPerFile: defaultMaxPerFile,
            AccountMaxOcrPagesPerFile: null,
            SystemMaxOcrPagesPerDay: defaultMaxPerDay,
            AccountMaxOcrPagesPerDay: null);
    }
}
