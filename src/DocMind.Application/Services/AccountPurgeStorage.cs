using DocMind.Application.Abstractions;

namespace DocMind.Application.Services;

public static class AccountPurgeStorage
{
    public static async Task DeleteAsync(AccountDataPurgeResult purge, IObjectStorage objects,
        IOcrPageStorage pages, IAccountLifecycleStore store, CancellationToken ct)
    {
        if (purge.SoleTenantOwner)
        {
            await objects.DeletePrefixAsync(DocumentObjectKeys.TenantPrefix(purge.TenantId), ct);
        }
        else
        {
            foreach (var id in purge.PurgedDocumentIds)
                await objects.DeletePrefixAsync(DocumentObjectKeys.Prefix(purge.TenantId, id), ct);
        }
        foreach (var id in purge.PurgedDocumentIds)
            await pages.DeleteDocumentPagesAsync(id, ct);
        await store.CompletePurgeStorageAsync(purge, ct);
    }
}
