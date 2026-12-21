namespace DocMind.Application.Services;

/// <summary>
/// Ambient scope carrying the active DocumentId and TenantId during ingestion so parsers
/// and singleton OCR services can persist per-page images and tenant-scoped OCR cache entries
/// without breaking the IDocumentParser contract.
/// </summary>
public static class OcrIngestionScope
{
    private static readonly AsyncLocal<Guid?> CurrentDocId = new();
    private static readonly AsyncLocal<Guid?> CurrentTenant = new();

    public static Guid? CurrentDocumentId => CurrentDocId.Value;
    public static Guid? CurrentTenantId => CurrentTenant.Value;

    public static IDisposable Begin(Guid documentId, Guid? tenantId = null)
    {
        var prevDoc = CurrentDocId.Value;
        var prevTenant = CurrentTenant.Value;
        CurrentDocId.Value = documentId;
        if (tenantId.HasValue) CurrentTenant.Value = tenantId.Value;
        return new ScopeGuard(prevDoc, prevTenant);
    }

    private sealed class ScopeGuard(Guid? prevDoc, Guid? prevTenant) : IDisposable
    {
        public void Dispose()
        {
            CurrentDocId.Value = prevDoc;
            CurrentTenant.Value = prevTenant;
        }
    }
}
