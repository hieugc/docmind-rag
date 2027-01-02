namespace DocMind.Infrastructure.Options;

public sealed class RagOptions
{
    public const string SectionName = "Rag";

    public int MaxQueryChars { get; set; } = 4000;
    public int FullContextMaxTokens { get; set; } = 40000;
    public int? ChatMaxOutputTokens { get; set; }
    public int QueryRewriteMaxOutputTokens { get; set; } = 512;
    public int TreeSummaryMaxOutputTokens { get; set; } = 800;
    public int GroundingJudgeMaxOutputTokens { get; set; } = 2048;
    public int EvaluationMaxOutputTokens { get; set; } = 1200;
    public int QueryRewriteTimeoutMs { get; set; } = 8000;
    public bool EnableQueryRewrite { get; set; } = true;
    public int EvaluationAnswerTimeoutMs { get; set; } = 60000;
    public int GroundingJudgeTimeoutMs { get; set; } = 45000;
    public int CloudFirstTokenTimeoutSec { get; set; } = 45;
    public int LocalFirstTokenTimeoutSec { get; set; } = 120;
    public string RetrievalMode { get; set; } = "Fast";
    public int MaxRetrievalRounds { get; set; } = 2;
    public int MaxToolCallsPerRequest { get; set; } = 4;
    public int MaxRetrievalBudgetMs { get; set; } = 20_000;
    public int MaxSupplementaryEvidenceTokens { get; set; } = 16_000;
}
