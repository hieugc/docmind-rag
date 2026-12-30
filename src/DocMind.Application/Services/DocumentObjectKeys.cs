using System.Globalization;

namespace DocMind.Application.Services;

public static class DocumentObjectKeys
{
    public static string TenantPrefix(Guid tenantId) => $"tenants/{tenantId:N}/";

    public static string Prefix(Guid tenantId, Guid documentId) => $"tenants/{tenantId:N}/documents/{documentId:N}/";

    public static string Original(Guid tenantId, Guid documentId) => Prefix(tenantId, documentId) + "original";

    public static string Figures(Guid tenantId, Guid documentId, Guid attemptId)
        => Prefix(tenantId, documentId) + $"figures/{attemptId:N}/";

    public static string Diagnostics(Guid tenantId, Guid documentId)
        => Prefix(tenantId, documentId) + "diagnostics/";

    public static string DiagnosticPage(Guid tenantId, Guid documentId, int page)
        => Diagnostics(tenantId, documentId) + FormattableString.Invariant($"page-{page}/");
    public static string PdfStages(Guid tenantId, string contentHash)
        => $"tenants/{tenantId:N}/pdf-stages/{contentHash}/";

    public static string NotebookAudioPrefix(Guid tenantId, Guid notebookId)
        => $"tenants/{tenantId:N}/notebooks/{notebookId:N}/audio/";

    public static string NotebookAudio(Guid tenantId, Guid notebookId, Guid audioId)
        => NotebookAudioPrefix(tenantId, notebookId) + $"{audioId:N}.mp3";

    public static string LegacyAudio(Guid tenantId, Guid audioId)
        => $"tenants/{tenantId:N}/audio/{audioId:N}.mp3";
}
