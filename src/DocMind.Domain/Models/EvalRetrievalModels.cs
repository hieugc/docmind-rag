namespace DocMind.Domain.Models;

public sealed record EvalFact(string Text, Guid? ChunkId = null, int? Page = null,
    string? Sheet = null, int? Row = null, string? Xpath = null);

public sealed record EvalSource(Guid DocumentId, int Version, IReadOnlyList<EvalFact>? Facts = null);

public sealed record EvalEvidence(
    IReadOnlyList<Guid> ChunkIds, int FoundSources, int RequiredSources, int FoundFacts, int RequiredFacts)
{
    public double? SourceCoverage => RequiredSources == 0 ? null : (double)FoundSources / RequiredSources;
    public double? FactCoverage => RequiredFacts == 0 ? null : (double)FoundFacts / RequiredFacts;
}

public sealed record EvalRanking(EvalEvidence Direct, int? FirstMatchRank)
{
    public bool HitAtK => FirstMatchRank.HasValue;
    public double? RecallAtK => Direct.SourceCoverage;
    public double RrAtK => FirstMatchRank is int rank ? 1d / rank : 0;
}

public sealed record EvalRetrievalStep(
    int Step, int Round, string Tool, EvalRanking? Ranking, EvalEvidence Evidence);

public sealed record EvalCaseRetrieval(
    IReadOnlyList<EvalSource>? RequiredSources,
    IReadOnlyList<string> ExpectedKeywords,
    bool ExpectRefusal,
    bool? RefusalCorrect,
    EvalRanking? Ranking,
    IReadOnlyList<EvalRetrievalStep> Steps,
    EvalEvidence BeforeRecovery,
    EvalEvidence Final,
    double? RecoveryCoverage);

public sealed record EvalMetric(double? Value, int Count);

public sealed record EvalRetrievalSummary(
    int Version,
    EvalMetric RecallAtK,
    EvalMetric MrrAtK,
    EvalMetric SourceCoverage,
    EvalMetric FactCoverage,
    EvalMetric RecoveryCoverage,
    EvalMetric RefusalAccuracy);
