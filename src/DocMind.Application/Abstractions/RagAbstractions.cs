using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Abstractions;

public enum AccessScopeMode
{
    SelfOnly = 0,
    AdminRepair = 1
}

public interface ITenantContext
{
    Guid TenantId { get; }
    Guid? AccountId { get; }
    string Role { get; }
    bool IsAdmin { get; }
    bool IsAuthenticated { get; }
}

public interface IAccessContext : ITenantContext
{
    string OwnerUserId { get; }
    AccessScopeMode ScopeMode { get; }
}

public static class TenantContextExtensions
{
    public static string GetOwnerUserId(this ITenantContext context)
        => context is IAccessContext access
            ? access.OwnerUserId
            : AccessOwnership.NormalizeOwner(context.AccountId?.ToString("D"));

    public static AccessScopeMode GetScopeMode(this ITenantContext context)
        => context is IAccessContext access ? access.ScopeMode : AccessScopeMode.SelfOnly;
}

public sealed class ConcurrencyConflictException(string message) : InvalidOperationException(message);

public interface ITenantPolicyStore
{
    Task<Tenant?> GetTenantAsync(Guid tenantId, CancellationToken ct = default);
    Task<Tenant> EnsureTenantAsync(Guid tenantId, string? defaultName = null, CancellationToken ct = default);
    Task<Tenant> UpsertTenantAsync(Tenant tenant, CancellationToken ct = default);
}

public interface IAdminAuditStore
{
    Task RecordAuditEventAsync(AdminAuditEvent auditEvent, CancellationToken ct = default);
    Task<IReadOnlyList<AdminAuditEvent>> ListAuditEventsAsync(Guid? targetTenantId = null, Guid? documentId = null, int limit = 100, CancellationToken ct = default);
}

public sealed record OcrPipelineModeBreakdown(string PipelineMode, int Documents, int NeedsReviewDocuments);

public sealed record OcrCategoryBreakdown(string ErrorCategory, int Count, double AverageCer);

public sealed record OcrModelBreakdown(string OcrProvider, string OcrModel, int Count, double AverageCer);

public sealed record OcrLearningAnalytics(
    int TotalOcrDocuments,
    int VerifiedDocuments,
    int NeedsReviewDocuments,
    int RejectedDocuments,
    double NeedsReviewRate,
    int TotalCorrections,
    double? AverageCer,
    IReadOnlyList<OcrPipelineModeBreakdown> ByPipelineMode,
    IReadOnlyList<OcrCategoryBreakdown> CorrectionsByCategory,
    IReadOnlyList<OcrModelBreakdown> CorrectionsByModel);

public sealed record OcrGoldenSample(
    Guid CorrectionId,
    Guid? DocumentId,
    string? FileName,
    string ContentHash,
    int PageNumber,
    string OcrPipelineMode,
    string OcrProvider,
    string OcrModel,
    string? PromptHash,
    string ErrorCategory,
    string BeforeText,
    string ExpectedText,
    double CharacterErrorRate,
    DateTimeOffset CreatedAtUtc);

public sealed record OcrGoldenDatasetExport(
    string SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    int SampleCount,
    double? AverageCer,
    IReadOnlyList<OcrGoldenSample> Samples);

public interface IOcrCorrectionStore
{
    Task RecordCorrectionAsync(OcrCorrection correction, CancellationToken ct = default);
    Task<IReadOnlyList<OcrCorrection>> ListCorrectionsAsync(Guid? tenantId = null, Guid? documentId = null, int limit = 100, CancellationToken ct = default);
    Task<OcrLearningAnalytics> GetOcrLearningAnalyticsAsync(Guid? tenantId = null, CancellationToken ct = default);
    Task<OcrGoldenDatasetExport> ExportGoldenDatasetAsync(Guid? tenantId = null, int limit = 200, bool anonymized = false, CancellationToken ct = default);
}

public sealed record AdminRepairTarget(
    Guid TenantId,
    string OwnerUserId,
    Guid? DocumentId,
    Guid? ActorAccountId,
    string ActorLabel,
    string Action,
    string? Reason = null);

public interface IAdminDocumentAccess
{
    Task<TResult> RunInTargetScopeAsync<TResult>(
        AdminRepairTarget target,
        Func<IServiceProvider, CancellationToken, Task<TResult>> action,
        CancellationToken ct = default,
        string? beforeHash = null,
        Func<TResult, string?>? afterHashSelector = null);
}

public sealed record QuotaCheckResult(
    bool Allowed,
    string? ErrorCode = null,
    int RemainingToday = 0,
    int MaxRequestsPerDay = 0,
    DateTimeOffset? ResetAtUtc = null,
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record QuotaStatus(
    Guid TenantId,
    string Role,
    string Label,
    int RequestsUsedToday,
    int MaxRequestsPerDay,
    int MaxNotebooks,
    int MaxDocuments,
    long MaxFileSizeBytes,
    DateTimeOffset QuotaResetAtUtc,
    DateTimeOffset ExpiresAtUtc,
    bool IsBypass,
    int DocumentsUsed = 0,
    int TotalOcrPagesUsed = 0,
    int? MaxTotalOcrPages = null,
    int? MaxOcrPagesPerFile = null,
    int? MaxOcrPagesPerDay = null,
    int? SystemMaxOcrPagesPerFile = null,
    int? AccountMaxOcrPagesPerFile = null,
    int? SystemMaxOcrPagesPerDay = null,
    int? AccountMaxOcrPagesPerDay = null);

public interface IQuotaService
{
    Task<QuotaCheckResult> TryConsumeRequestAsync(CancellationToken ct = default);
    Task<QuotaStatus?> GetCurrentQuotaAsync(CancellationToken ct = default);
}

public sealed record OcrResult(string MarkdownText, double Confidence, string? Warning = null, bool CacheHit = false)
{
    public bool AmountVerified { get; init; }
    public bool ForceNeedsReview { get; init; }
    public string? ValidationWarning { get; init; }
    public bool IsTruncated { get; init; }
}

public interface IOcrService
{
    Task<OcrResult> ExtractMarkdownAsync(
        byte[] imageBytes,
        string mimeType,
        string contextHint,
        CancellationToken ct = default);
}

public interface IDocumentParser
{
    bool CanParse(string fileName, string contentType);
    Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default);
}

public sealed record ParsedSegment(
    string Text,
    int? PageNumber,
    string? SectionTitle,
    bool IsOcr = false,
    double? OcrConfidence = null,
    bool NeedsReview = false,
    DocumentSourceMeta? SourceMeta = null,
    IReadOnlyList<DocumentBranch>? TreePath = null,
    ParsedSheet? Table = null);

public interface ITextChunker
{
    IReadOnlyList<ChunkDraft> Chunk(IReadOnlyList<ParsedSegment> segments, int maxChars = 800, int overlapChars = 150);
}

public sealed record ChunkDraft(
    int Index,
    string Content,
    int? PageNumber,
    string? SectionTitle,
    int TokenEstimate,
    bool IsOcr = false,
    double? OcrConfidence = null,
    bool NeedsReview = false,
    DocumentSourceMeta? SourceMeta = null,
    Guid? NodeId = null);

public sealed record AudioSynthesisOutcome(IReadOnlyList<byte[]>? Clips, string? FallbackReason = null);

public interface IAudioSpeechSynthesizer
{
    Task<IReadOnlyList<byte[]>?> SynthesizeDialogueAsync(IReadOnlyList<AudioDialogueTurn> script, CancellationToken ct = default);

    async Task<AudioSynthesisOutcome> SynthesizeWithFallbackAsync(
        IReadOnlyList<AudioDialogueTurn> script,
        CancellationToken ct = default)
        => new(await SynthesizeDialogueAsync(script, ct), null);
}

public sealed record AccountPatch(
    bool? IsRevoked = null,
    DateTimeOffset? ExpiresAtUtc = null,
    int? MaxDocuments = null,
    int? MaxRequestsPerDay = null,
    bool HasMaxOcrPagesPerFile = false,
    int? MaxOcrPagesPerFile = null,
    bool HasMaxOcrPagesPerDay = false,
    int? MaxOcrPagesPerDay = null,
    bool HasMaxTotalOcrPages = false,
    int? MaxTotalOcrPages = null);

public interface IDocumentStore
{
    Task<Notebook> EnsureDefaultNotebookAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Notebook>> ListNotebooksAsync(CancellationToken ct = default);
    Task<Notebook?> GetNotebookAsync(Guid id, CancellationToken ct = default);
    Task SaveNotebookAsync(Notebook notebook, CancellationToken ct = default);
    async Task<bool> TryCreateNotebookAsync(Notebook notebook, int? maxNotebooks, CancellationToken ct = default)
    {
        if (maxNotebooks is int limit && (await ListNotebooksAsync(ct)).Count >= limit)
            return false;
        await SaveNotebookAsync(notebook, ct);
        return true;
    }
    Task<bool> DeleteNotebookAsync(Guid id, CancellationToken ct = default);
    Task<bool> DismissNotebookFromWorkspaceAsync(Guid id, CancellationToken ct = default);

    Task<KnowledgeDocument?> FindByHashAsync(string contentHash, Guid notebookId, CancellationToken ct = default);
    Task<KnowledgeDocument?> GetAsync(Guid id, CancellationToken ct = default);
    Task<KnowledgeDocument?> GetMetadataAsync(Guid id, CancellationToken ct = default) => GetAsync(id, ct);
    Task<IReadOnlyList<KnowledgeDocument>> ListAsync(Guid? notebookId = null, CancellationToken ct = default);
    Task<int> CountLogicalDocumentsAsync(CancellationToken ct = default);
    Task SaveAsync(KnowledgeDocument document, CancellationToken ct = default);
    Task UpdateDocumentStatusAsync(Guid documentId, DocumentStatus status, int chunkCount, string? errorMessage = null, CancellationToken ct = default);
    Task<bool> SetSelectedAsync(Guid id, bool isSelected, CancellationToken ct = default);
    Task<bool> DismissFromWorkspaceAsync(Guid id, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<DocumentChunk>> GetChunksByNotebookAsync(
        Guid notebookId,
        IReadOnlyList<Guid>? documentIds = null,
        int limit = 24,
        CancellationToken ct = default,
        IReadOnlyList<Guid>? selectedNodeIds = null);
    Task<IReadOnlyList<DocumentChunk>> ListChunksByDocumentAsync(Guid documentId, CancellationToken ct = default);
    Task<RetrievalResult?> GetScopedCitationAsync(Guid chunkId, CancellationToken ct = default)
        => Task.FromResult<RetrievalResult?>(null);
    Task<Services.EmbeddingContext?> GetEmbeddingContextAsync(Guid chunkId, CancellationToken ct = default);
    Task<Notebook?> UpdateNotebookAgentPromptAsync(
        Guid notebookId,
        string? agentPrompt,
        string? agentPromptHash,
        CancellationToken ct = default)
        => Task.FromResult<Notebook?>(null);

    Task<DocumentChunk?> UpdateChunkAsync(
        Guid chunkId,
        string content,
        float[] embedding,
        int tokenEstimate,
        bool needsReview,
        CancellationToken ct = default);

    Task<DocumentChunk?> UpdateChunkWithCorrectionAsync(
        Guid chunkId,
        string content,
        float[] embedding,
        int tokenEstimate,
        bool needsReview,
        long? expectedRowVersion,
        string? errorCategory,
        Guid? actorAccountId,
        string? ocrProvider = null,
        string? ocrModel = null,
        string? promptHash = null,
        CancellationToken ct = default)
        => UpdateChunkAsync(chunkId, content, embedding, tokenEstimate, needsReview, ct);

    Task<KnowledgeDocument?> UpdateDocumentQualityStatusAsync(
        Guid documentId,
        OcrQualityStatus qualityStatus,
        int? needsReviewPageCount = null,
        string? qualityIssuesJson = null,
        CancellationToken ct = default)
        => Task.FromResult<KnowledgeDocument?>(null);

    Task SaveJobAsync(IngestionJob job, CancellationToken ct = default);
    Task<IngestionJob?> GetJobAsync(Guid jobId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, IngestionJob>> GetLatestJobsByDocumentIdsAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken ct = default);
    Task<IReadOnlyList<IngestionJob>> ListPendingJobsAsync(CancellationToken ct = default);

    Task SaveAccountAsync(ProvisionedAccount account, CancellationToken ct = default);
    Task<bool> MarkInviteRedeemedAsync(Guid accountId, DateTimeOffset redeemedAtUtc, CancellationToken ct = default);
    Task<ProvisionedAccount?> PatchAccountAsync(Guid accountId, AccountPatch patch, CancellationToken ct = default);
    Task<ProvisionedAccount?> GetAccountByIdAsync(Guid accountId, CancellationToken ct = default);
    Task<ProvisionedAccount?> GetAccountByTokenHashAsync(string tokenHash, CancellationToken ct = default);
    Task<ProvisionedAccount?> GetAccountByEmailAsync(string normalizedEmail, CancellationToken ct = default);
    Task<IReadOnlyList<ProvisionedAccount>> ListAccountsAsync(CancellationToken ct = default);
    Task<QuotaCheckResult> TryConsumeAccountRequestAsync(Guid accountId, CancellationToken ct = default);
    Task<DateTimeOffset?> RevokeAccountTokensAsync(Guid accountId, DateTimeOffset notBeforeUtc, CancellationToken ct = default)
        => Task.FromResult<DateTimeOffset?>(notBeforeUtc);

    Task<IReadOnlyList<StudioArtifact>> ListArtifactsAsync(Guid notebookId, CancellationToken ct = default);
    Task SaveArtifactAsync(StudioArtifact artifact, CancellationToken ct = default);

    Task<IReadOnlyList<Note>> ListNotesAsync(Guid notebookId, CancellationToken ct = default);
    Task<Note?> GetNoteAsync(Guid noteId, CancellationToken ct = default);
    Task SaveNoteAsync(Note note, CancellationToken ct = default);
    Task<bool> DeleteNoteAsync(Guid noteId, CancellationToken ct = default);

    Task<IReadOnlyList<ChatSession>> ListChatSessionsAsync(Guid notebookId, CancellationToken ct = default);
    Task<ChatSession?> GetChatSessionAsync(Guid sessionId, CancellationToken ct = default);
    Task SaveChatSessionAsync(ChatSession session, CancellationToken ct = default);
    Task<bool> DeleteChatSessionAsync(Guid sessionId, CancellationToken ct = default);
    Task<IReadOnlyList<StoredChatMessage>> ListChatMessagesAsync(Guid sessionId, CancellationToken ct = default);
    Task SaveChatMessageAsync(StoredChatMessage message, CancellationToken ct = default);

    Task SaveEvalRunAsync(EvalRun run, CancellationToken ct = default);
    Task<IReadOnlyList<EvalRun>> ListEvalRunsAsync(int limit = 20, CancellationToken ct = default);

    Task<IReadOnlyList<RetrievalResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK,
        Guid? documentIdFilter = null,
        Guid? notebookId = null,
        IReadOnlyList<Guid>? documentIds = null,
        CancellationToken ct = default,
        IReadOnlyList<Guid>? selectedNodeIds = null,
        bool vectorOnly = false);

    Task<IReadOnlyList<RetrievalResult>?> TryGetScopedFullContextAsync(
        RetrievalScope scope,
        int maxTokens,
        CancellationToken ct = default);
}

public sealed record AccountDataPurgeResult(
    Guid AccountId,
    Guid TenantId,
    int DeletedDocuments,
    int DeletedNotebooks,
    int DeletedSessions,
    IReadOnlyList<Guid> PurgedDocumentIds,
    bool Revoked,
    bool SoleTenantOwner = true);

public sealed class ProtectedAccountPurgeException(Guid accountId)
    : InvalidOperationException($"Account {accountId} is protected and cannot be purged.");

public interface IAccountLifecycleStore
{
    Task CompletePurgeStorageAsync(AccountDataPurgeResult purge, CancellationToken ct = default);

    Task<AccountDataPurgeResult?> PurgeRecruiterTenantDataAsync(
        Guid accountId,
        Guid protectedDemoTenantId,
        bool revokeAccount,
        DateTimeOffset? expiredBeforeUtc = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<Guid>> ListExpiredRecruiterAccountIdsForPurgeAsync(
        DateTimeOffset expiredBeforeUtc,
        Guid protectedDemoTenantId,
        CancellationToken ct = default);
}
