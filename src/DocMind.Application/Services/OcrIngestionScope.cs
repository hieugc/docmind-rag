namespace DocMind.Application.Services;

/// <summary>
/// Ambient scope carrying the active DocumentId during ingestion so parsers can persist
/// per-page OCR source images without breaking the IDocumentParser contract.
/// </summary>
public static class OcrIngestionScope
{
    private static readonly AsyncLocal<Guid?> CurrentDocId = new();

    public static Guid? CurrentDocumentId => CurrentDocId.Value;

    public static IDisposable Begin(Guid documentId)
    {
        var previous = CurrentDocId.Value;
        CurrentDocId.Value = documentId;
        return new ScopeGuard(previous);
    }

    private sealed class ScopeGuard(Guid? previous) : IDisposable
    {
        public void Dispose() => CurrentDocId.Value = previous;
    }
}
