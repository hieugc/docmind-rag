using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.Infrastructure.Persistence;

internal sealed class ParallelRetrieval(IServiceScopeFactory factory, ITenantContext tenant) : IParallelRetrieval
{
    public async Task<(IReadOnlyList<RetrievalResult> Hits, RetrievalMetrics Metrics)> SearchAsync(
        string query, RetrievalScope scope, int topK, CancellationToken ct)
    {
        // Parallel subqueries require independent DbContext instances with the same tenant.
        await using var child = factory.CreateAsyncScope();
        child.ServiceProvider.GetRequiredService<MutableTenantContext>()
            .Set(tenant.TenantId, tenant.AccountId, tenant.Role, tenant.IsAuthenticated);
        var service = child.ServiceProvider.GetRequiredService<RagChatService>();
        var result = await service.RetrieveAsync(query, scope, topK, ct);
        return (result.Hits, result.Metrics);
    }
}
