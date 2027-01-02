using System.Text.Json.Serialization;
using DocMind.Domain.Entities;

namespace DocMind.Domain.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RetrievalMode
{
    Fast,
    Auto
}

public sealed record RetrievalResult(
    Guid ChunkId,
    Guid DocumentId,
    string FileName,
    int ChunkIndex,
    string Content,
    string? SectionTitle,
    int? PageNumber,
    double VectorScore,
    double LexicalScore,
    double RrfScore,
    bool IsOcr = false,
    double? OcrConfidence = null,
    bool NeedsReview = false,
    Guid? NodeId = null,
    DocumentSourceMeta? SourceMeta = null,
    string? Breadcrumb = null,
    string? ContextExcerpt = null,
    double? RerankScore = null,
    bool VectorRanked = false,
    bool LexicalRanked = false);

public sealed record Citation(
    int Index,
    Guid ChunkId,
    Guid DocumentId,
    string FileName,
    int? PageNumber,
    string? SectionTitle,
    string Snippet,
    double Score,
    bool IsOcr = false,
    double? OcrConfidence = null,
    bool NeedsReview = false,
    DocumentSourceMeta? SourceMeta = null,
    double? VectorScore = null,
    double? LexicalScore = null,
    double? RerankScore = null);

public sealed record UpdateChunkRequest(
    string Content,
    bool MarkReviewed = true,
    string? ErrorCategory = null,
    string? Reason = null);

public sealed record UpdateNotebookAgentPromptRequest(string? AgentPrompt);

public sealed record UpdateTenantPolicyRequest(
    string? Name = null,
    string? DefaultAgentPrompt = null,
    LowOcrQualityAction? LowOcrQualityAction = null,
    bool? RequireExplicitDocuments = null,
    decimal? MaxDailySpendUsd = null,
    int? MaxOcrCallsPerDay = null,
    string? SigningKeyRef = null);

public sealed record AdminDocumentQualityActionRequest(string? Reason = null);

public sealed record DocumentDiagnostic(
    Guid DocumentId,
    string FileName,
    string LifecycleStatus,
    string OcrQualityStatus,
    string? Reason = null);

public sealed record ChatTurn(string Role, string Content);

public sealed record ChatRequest(
    string Query,
    IReadOnlyList<ChatTurn>? History = null,
    int TopK = 5,
    Guid? DocumentIdFilter = null,
    Guid? NotebookId = null,
    IReadOnlyList<Guid>? DocumentIds = null,
    Guid? SessionId = null,
    IReadOnlyList<Guid>? SelectedNodeIds = null,
    RetrievalMode? RetrievalMode = null,
    string? Scope = null);

public sealed record TruncatedSourceNotice(
    Guid DocumentId,
    string FileName,
    int IndexedPageCount,
    int OriginalPageCount);

public sealed record RetrievalMetrics(
    long RetrievalMs,
    long EmbeddingMs,
    int CandidateCount,
    string Provider,
    long RerankMs = 0,
    bool Reranked = false,
    bool RerankFallback = false,
    string? RewrittenQuery = null,
    bool FullContextUsed = false,
    bool Abstained = false,
    double? TopRerankScore = null,
    int FilteredByCutoffCount = 0,
    long? CachedInputTokens = null,
    IReadOnlyList<TruncatedSourceNotice>? TruncatedSources = null,
    long? TtftMs = null,
    long? GenerationMs = null,
    bool TableCalculationUsed = false,
    string? ContextStrategy = null,
    EvidenceAssessment? EvidenceAssessment = null,
    ClaimGroundingSummary? ClaimGrounding = null,
    string? RetrievalMode = null,
    int RetrievalRounds = 1,
    int ToolCallsExecuted = 0,
    string? SupplementaryStopReason = null,
    long? PlannerMs = null,
    long? RewriteMs = null,
    long? TableQueryMs = null,
    long? RerankQueueMs = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    string? AgentPromptHash = null);

public sealed record ChatStreamEvent(
    string Type,
    string? Delta = null,
    IReadOnlyList<Citation>? Citations = null,
    RetrievalMetrics? Metrics = null,
    string? Error = null,
    Guid? SessionId = null,
    Guid? MessageId = null,
    IReadOnlyList<DocumentDiagnostic>? DocumentDiagnostics = null);

public sealed record StudioGenerateRequest(
    StudioArtifactType Type,
    IReadOnlyList<Guid>? DocumentIds = null,
    IReadOnlyList<Guid>? SelectedNodeIds = null);

public sealed record AudioOverviewRequest(IReadOnlyList<Guid>? DocumentIds = null, IReadOnlyList<Guid>? SelectedNodeIds = null);

public sealed record AudioDialogueTurn(string Speaker, string Text, string? AudioUrl = null);

public sealed record AudioOverviewResult(
    Guid Id,
    Guid NotebookId,
    string Title,
    string Mode,
    string? AudioUrl,
    IReadOnlyList<AudioDialogueTurn> Script,
    DateTimeOffset CreatedAtUtc,
    string? FallbackReason = null);

public sealed record CreateNoteRequest(string Title, string Content);
public sealed record CreateNotebookRequest(string Title, string? Description = null);

public sealed record CreateAccountRequest(
    string Label,
    int MaxNotebooks = 3,
    int MaxDocuments = 0,
    long MaxFileSizeBytes = 10 * 1024 * 1024,
    int MaxRequestsPerDay = 50,
    int TtlHours = 72,
    bool SeedSampleDocs = true,
    int? MaxOcrPagesPerFile = null,
    int? MaxOcrPagesPerDay = null,
    string? Email = null,
    string? Password = null,
    int? MaxTotalOcrPages = null,
    AccountRole Role = AccountRole.Recruiter,
    Guid? TenantId = null);

public sealed record UpdateAccountRequest(
    bool? IsRevoked = null,
    int? ExtendHours = null,
    DateTimeOffset? ExpiresAtUtc = null,
    int? MaxDocuments = null,
    int? MaxRequestsPerDay = null,
    int? MaxOcrPagesPerFile = null,
    int? MaxOcrPagesPerDay = null,
    int? MaxTotalOcrPages = null);

public sealed record RedeemInviteRequest(string InviteToken);
public sealed record AdminLoginRequest(string AdminKey);
public sealed record PasswordLoginRequest(string Email, string Password);

public sealed record EvalQuery(
    string Query,
    string ExpectedSourceFile,
    IReadOnlyList<string> ExpectedKeywords,
    bool ExpectRefusal = false,
    IReadOnlyList<EvalSource>? RequiredSources = null)
{
    public string ExpectedSourceFile { get; init; } = ExpectedSourceFile ?? "";
    public IReadOnlyList<string> ExpectedKeywords { get; init; } = ExpectedKeywords ?? [];
}

public enum EvaluationPipeline
{
    Default,
    VectorOnly,
    HybridRrf,
    TreeRerank,
    FullPipeline
}

public static class GroundingStatuses
{
    public const string Scored = "Scored";
    public const string AnswerTimeout = "AnswerTimeout";
    public const string JudgeTimeout = "JudgeTimeout";
    public const string JudgeInvalidOutput = "JudgeInvalidOutput";
    public const string NoClaims = "NoClaims";
    public const string Refusal = "Refusal";
    public const string Unavailable = "Unavailable";
}

public sealed record EvalCaseResult(
    string Query,
    string ExpectedSourceFile,
    bool HitAtK,
    double ReciprocalRank,
    long RetrievalMs,
    IReadOnlyList<string> TopSources,
    double? FaithfulnessScore = null,
    double? CitationAccuracy = null,
    bool Reranked = false,
    bool RerankFallback = false,
    string? GroundingStatus = null,
    int? ClaimCount = null,
    int? CitationCount = null,
    double? CitationRecall = null,
    int? OutOfRangeCitationsCount = null,
    double? TopRerankScore = null,
    bool Abstained = false,
    int? FilteredByCutoffCount = null,
    Guid? FeedbackId = null,
    string? Tier = null,
    double? AnswerRelevancy = null,
    EvalCaseRetrieval? Retrieval = null);

public sealed record EvalReport(
    int TotalQueries,
    int TopK,
    double RecallAtK,
    double MeanReciprocalRank,
    double AvgRetrievalMs,
    IReadOnlyList<EvalCaseResult> Cases,
    double? FaithfulnessScore = null,
    double? CitationAccuracy = null,
    string? Pipeline = null,
    int RerankedCases = 0,
    int RerankFallbackCases = 0,
    string? Provider = null,
    string? ChatModel = null,
    string? EmbeddingModel = null,
    Guid? RunId = null,
    int? JudgedCases = null,
    double? JudgeCoverage = null,
    double? CitationRecall = null,
    double? AnswerRelevancy = null,
    EvalRetrievalSummary? Retrieval = null);
