using DocMind.Application.Abstractions;

namespace DocMind.Application.Services;

public static class OcrIngestionScope
{
    private static readonly AsyncLocal<DocumentScope?> Document = new();
    private static readonly AsyncLocal<int?> Page = new();
    private static readonly AsyncLocal<OcrBatchTelemetry?> BatchTelemetry = new();

    public static Guid? CurrentDocumentId => Document.Value?.Id;
    public static Guid? CurrentTenantId => Document.Value?.TenantId;
    public static Guid? CurrentAccountId => Document.Value?.AccountId;
    public static Guid? CurrentAssetAttemptId => Document.Value?.AssetAttemptId;
    public static string? CurrentCacheOwnerKey => Document.Value?.CacheOwnerKey;
    public static string? CurrentContentHash => Document.Value?.ContentHash;
    public static int? CurrentPageNumber => Page.Value;

    public static PdfCheckpoints? Checkpoints => Document.Value?.Checkpoints;
    public static PromptSession? Prompts => Document.Value?.Prompts;
    public static PdfStageRunContext? StageContext => Document.Value?.StageContext;
    public static bool IsLayoutPipelineActive => Document.Value?.UseLayoutPipeline == true;
    public static OcrBatchTelemetry? CurrentBatchTelemetry => BatchTelemetry.Value;

    public static void MarkLayoutPipeline()
    {
        if (Document.Value is { } document)
            document.UseLayoutPipeline = true;
    }

    public static bool TryClaimPhysicalPageForRun(int pageNumber)
    {
        if (Document.Value is not { UseLayoutPipeline: true } document)
            return false;
        lock (document.Pages)
            return document.ClaimedPhysicalPages.Add(pageNumber);
    }

    public static void RecordPageBounds(int originalPages, int indexedPages)
    {
        if (Document.Value is not { } document) return;
        document.OriginalPageCount = originalPages;
        document.IndexedPageCount = indexedPages;
    }

    public static (int? OriginalPages, int? IndexedPages) GetPageBounds()
        => Document.Value is { } document
            ? (document.OriginalPageCount, document.IndexedPageCount)
            : (null, null);

    public static IDisposable Begin(Guid documentId, Guid? tenantId = null, Guid? accountId = null,
        Guid? assetAttemptId = null, PromptSession? prompts = null, PdfCheckpoints? checkpoints = null,
        PdfStageRunContext? stageContext = null, string? cacheOwnerKey = null, string? contentHash = null)
    {
        var previous = Document.Value;
        Document.Value = new DocumentScope(documentId, tenantId, accountId, assetAttemptId, prompts, checkpoints,
            stageContext, cacheOwnerKey, contentHash);
        return new RestoreScope(() => Document.Value = previous);
    }

    public static IDisposable BeginPage(int pageNumber)
    {
        var previous = Page.Value;
        Page.Value = pageNumber;
        return new RestoreScope(() => Page.Value = previous);
    }

    public static IDisposable BeginBatchTelemetry(OcrBatchTelemetry telemetry)
    {
        var previous = BatchTelemetry.Value;
        BatchTelemetry.Value = telemetry;
        return new RestoreScope(() => BatchTelemetry.Value = previous);
    }

    public static void CheckFileAllowance(int limit)
    {
        if (Document.Value is not { } document || Page.Value is not { } page)
        {
            if (limit < 1) throw PageLimitExceeded(limit);
            return;
        }

        lock (document.Pages)
        {
            if (document.Pages.Contains(page)) return;
            if (document.Pages.Count >= limit) throw PageLimitExceeded(limit);
            document.Pages.Add(page);
        }
    }

    public static bool TryReserveEscalation(int maxPerPage, int maxPerDocument)
    {
        if (maxPerPage <= 0 || maxPerDocument <= 0) return false;
        if (Document.Value is not { } document) return true;

        var page = Page.Value ?? 0;
        lock (document.EscalationLock)
        {
            if (document.DocumentEscalations >= maxPerDocument) return false;
            var currentPage = document.PageEscalations.GetValueOrDefault(page);
            if (currentPage >= maxPerPage) return false;
            document.PageEscalations[page] = currentPage + 1;
            document.DocumentEscalations++;
            return true;
        }
    }

    private static OcrQuotaExceededException PageLimitExceeded(int limit)
        => new($"OCR file limit of {limit} pages exceeded.");

    private sealed record DocumentScope(Guid Id, Guid? TenantId, Guid? AccountId, Guid? AssetAttemptId,
        PromptSession? Prompts, PdfCheckpoints? Checkpoints, PdfStageRunContext? StageContext = null,
        string? CacheOwnerKey = null, string? ContentHash = null)
    {
        public bool UseLayoutPipeline { get; set; }
        public HashSet<int> Pages { get; } = [];
        public HashSet<int> ClaimedPhysicalPages { get; } = [];
        public int? OriginalPageCount { get; set; }
        public int? IndexedPageCount { get; set; }
        public object EscalationLock { get; } = new();
        public int DocumentEscalations { get; set; }
        public Dictionary<int, int> PageEscalations { get; } = [];
    }

    private sealed class RestoreScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

public sealed record OcrRegionTelemetry(
    string? PromptTask,
    long? PromptVersion,
    string? PromptHash,
    bool CacheHit,
    int Attempts,
    string Outcome,
    string? ErrorMessage,
    string? ValidationWarning = null,
    bool Escalated = false,
    string? EscalationReason = null,
    string? EscalatedModel = null);

public sealed class OcrBatchTelemetry(int count)
{
    public int Attempts { get; set; }
    public string? BatchError { get; set; }
    public OcrRegionTelemetry?[] Regions { get; } = new OcrRegionTelemetry?[count];
}
