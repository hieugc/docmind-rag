namespace DocMind.Domain.Models;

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
    double RrfScore);

public sealed record Citation(
    int Index,
    Guid ChunkId,
    Guid DocumentId,
    string FileName,
    int? PageNumber,
    string? SectionTitle,
    string Snippet,
    double Score);

public sealed record ChatTurn(string Role, string Content);

public sealed record ChatRequest(
    string Query,
    IReadOnlyList<ChatTurn>? History = null,
    int TopK = 5,
    Guid? DocumentIdFilter = null);

public sealed record RetrievalMetrics(
    long RetrievalMs,
    long EmbeddingMs,
    int CandidateCount,
    string Provider);

public sealed record ChatStreamEvent(
    string Type,
    string? Delta = null,
    IReadOnlyList<Citation>? Citations = null,
    RetrievalMetrics? Metrics = null,
    string? Error = null);

public sealed record EvalQuery(
    string Query,
    string ExpectedSourceFile,
    IReadOnlyList<string> ExpectedKeywords);

public sealed record EvalCaseResult(
    string Query,
    string ExpectedSourceFile,
    bool HitAtK,
    double ReciprocalRank,
    long RetrievalMs,
    IReadOnlyList<string> TopSources);

public sealed record EvalReport(
    int TotalQueries,
    int TopK,
    double RecallAtK,
    double MeanReciprocalRank,
    double AvgRetrievalMs,
    IReadOnlyList<EvalCaseResult> Cases);
