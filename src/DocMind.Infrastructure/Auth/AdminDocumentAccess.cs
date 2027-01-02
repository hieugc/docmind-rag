using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.Infrastructure.Auth;

/// <summary>
/// Executes cross-user GlobalAdmin repair/inspection actions inside an isolated child DI scope
/// (never mutating caller HttpContext claims) and writes an append-only <see cref="AdminAuditEvent"/>.
/// </summary>
public sealed class AdminDocumentAccess(
    IServiceScopeFactory scopeFactory,
    TimeProvider? timeProvider = null) : IAdminDocumentAccess
{
    public async Task<TResult> RunInTargetScopeAsync<TResult>(
        AdminRepairTarget target,
        Func<IServiceProvider, CancellationToken, Task<TResult>> action,
        CancellationToken ct = default,
        string? beforeHash = null,
        Func<TResult, string?>? afterHashSelector = null)
    {
        await using var childScope = scopeFactory.CreateAsyncScope();
        var sp = childScope.ServiceProvider;
        var owner = AccessOwnership.NormalizeOwner(target.OwnerUserId);
        sp.GetRequiredService<MutableTenantContext>().Set(
            target.TenantId,
            accountId: null,
            role: "Admin",
            isAuthenticated: true,
            ownerUserId: owner,
            scopeMode: AccessScopeMode.AdminRepair);

        var result = await action(sp, ct);

        var auditStore = sp.GetService<IAdminAuditStore>();
        if (auditStore is not null)
        {
            var afterHash = afterHashSelector is not null ? afterHashSelector(result) : null;
            await auditStore.RecordAuditEventAsync(new AdminAuditEvent
            {
                ActorAccountId = target.ActorAccountId,
                ActorLabel = string.IsNullOrWhiteSpace(target.ActorLabel) ? "Admin" : target.ActorLabel,
                TargetTenantId = target.TenantId,
                TargetOwnerUserId = owner,
                DocumentId = target.DocumentId,
                Action = target.Action,
                BeforeHash = beforeHash,
                AfterHash = afterHash,
                Reason = target.Reason,
                CreatedAtUtc = timeProvider?.GetUtcNow() ?? DateTimeOffset.UtcNow
            }, CancellationToken.None);
        }

        return result;
    }
}
