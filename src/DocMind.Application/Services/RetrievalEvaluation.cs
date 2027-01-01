using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

// Only evaluation creates this trace. A null ranked list means no ranking took place,
// whereas an empty list is a measured miss.
internal sealed class RetrievalTrace
{
    internal sealed record Step(string Tool, IReadOnlyList<RetrievalResult> Evidence,
        IReadOnlyList<RetrievalResult>? Ranked, int Round);

    public List<Step> Steps { get; } = [];
    public IReadOnlyList<RetrievalResult>? BeforeRecovery { get; private set; }

    public static RetrievalResult[] Top(IEnumerable<RetrievalResult> results, int topK)
        => results.DistinctBy(h => h.ChunkId).Take(topK).ToArray();

    public RetrievalResult[]? Direct(int topK)
        => Steps.Any(s => s.Ranked is not null)
            ? Top(Steps.SelectMany(s => s.Ranked ?? []), topK)
            : null;

    public void Record(string tool, IReadOnlyList<RetrievalResult> evidence, IReadOnlyList<RetrievalResult>? ranked = null)
        => Steps.Add(new(tool, evidence, ranked, 1));

    public void Recover(IReadOnlyList<RetrievalResult> before, IReadOnlyList<RetrievalResult> recovered, string tool = "crag")
    {
        BeforeRecovery = before.ToArray();
        Steps.Add(new(tool, recovered, null, 2));
    }
}

internal sealed class RetrievalEvaluation(EvalQuery query, int topK, IReadOnlyDictionary<Guid, int> versions)
{
    private readonly IReadOnlyList<EvalSource> sources = query.RequiredSources ?? [];
    private readonly bool legacy = query.RequiredSources is null && !query.ExpectRefusal
        && !string.IsNullOrWhiteSpace(query.ExpectedSourceFile);

    public static IReadOnlyDictionary<Guid, int> Versions(IEnumerable<KnowledgeDocument> documents)
        => documents.Where(d => d.IsActive && d.IsSelected && d.Status == DocumentStatus.Indexed
            && d.DeletedFromWorkspaceAtUtc is null).ToDictionary(d => d.Id, d => d.Version);

    public EvalCaseRetrieval Score(RetrievalTrace trace, IReadOnlyList<RetrievalResult> evidence, bool? refused)
    {
        var steps = trace.Steps.Select((step, i) => new EvalRetrievalStep(i + 1, step.Round, step.Tool,
            step.Ranked is null ? null : Rank(RetrievalTrace.Top(step.Ranked, topK)), Coverage(step.Evidence))).ToArray();
        var ranking = trace.Direct(topK) is { } direct ? Rank(direct) : null;
        var final = Coverage(evidence);
        var before = trace.BeforeRecovery is null ? final : Coverage(trace.BeforeRecovery);
        var missing = before.RequiredSources - before.FoundSources;
        double? recovery = trace.BeforeRecovery is not null && missing > 0
            ? (double)(final.FoundSources - before.FoundSources) / missing : null;

        return new(query.RequiredSources, query.ExpectedKeywords, query.ExpectRefusal,
            query.ExpectRefusal ? refused : null, ranking, steps, before, final, recovery);
    }

    private EvalRanking? Rank(RetrievalResult[] direct)
    {
        if (sources.Count == 0 && !legacy) return null;
        var first = Array.FindIndex(direct, hit => legacy
            ? LegacyMatch(hit)
            : sources.Any(source => Matches(source, hit) &&
                (source.Facts is not { Count: > 0 } || source.Facts.Any(f => Supports(f, hit)))));
        return new(Coverage(direct), first >= 0 ? first + 1 : null);
    }

    private EvalEvidence Coverage(IReadOnlyList<RetrievalResult> hits)
    {
        var ids = hits.Select(h => h.ChunkId).Distinct().ToArray();
        if (legacy)
            return new(ids, hits.Any(LegacyMatch) ? 1 : 0, 1, 0, 0);

        var found = 0;
        var facts = 0;
        var required = 0;
        var byDocument = hits.ToLookup(h => h.DocumentId);
        foreach (var source in sources)
        {
            required += source.Facts?.Count ?? 0;
            var matched = byDocument[source.DocumentId];
            if (!matched.Any(hit => Matches(source, hit))) continue;
            found++;
            facts += source.Facts?.Count(f => matched.Any(hit => Supports(f, hit))) ?? 0;
        }
        return new(ids, found, sources.Count, facts, required);
    }

    private bool Matches(EvalSource source, RetrievalResult hit)
        => hit.DocumentId == source.DocumentId && versions.TryGetValue(hit.DocumentId, out var version)
            && version == source.Version;

    private bool LegacyMatch(RetrievalResult hit)
        => hit.FileName.Contains(query.ExpectedSourceFile, StringComparison.OrdinalIgnoreCase)
            && (query.ExpectedKeywords.Count == 0
                || query.ExpectedKeywords.Any(k => hit.Content.Contains(k, StringComparison.OrdinalIgnoreCase)));

    private static bool Supports(EvalFact fact, RetrievalResult hit)
    {
        var meta = hit.SourceMeta;
        return (fact.ChunkId is null || fact.ChunkId == hit.ChunkId)
            && (fact.Page is null || fact.Page == (hit.PageNumber ?? meta?.Page))
            && (fact.Sheet is null || fact.Sheet == meta?.Sheet)
            && (fact.Row is null || meta?.RowStart <= fact.Row && fact.Row <= (meta?.RowEnd ?? meta?.RowStart))
            && (fact.Xpath is null || fact.Xpath == meta?.Xpath)
            && ContainsFact(hit.Content, fact.Text);
    }

    private static bool ContainsFact(string content, string text)
    {
        // A partial number (8% in 18%, or 8% in 1.8%) is not evidence for the expected value.
        if (string.IsNullOrWhiteSpace(text)) return false;
        for (var start = 0; start < content.Length;)
        {
            var index = content.IndexOf(text, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var end = index + text.Length;
            if (!(char.IsDigit(text[0]) && AdjacentDigit(index - 1, -1))
                && !(char.IsDigit(text[^1]) && AdjacentDigit(end, 1))) return true;
            start = index + 1;
        }
        return false;

        bool AdjacentDigit(int index, int direction)
        {
            if (index < 0 || index >= content.Length) return false;
            if (content[index] is ',' or '.') index += direction;
            return index >= 0 && index < content.Length && char.IsDigit(content[index]);
        }
    }

    public static EvalRetrievalSummary Summarize(IReadOnlyList<EvalCaseResult> cases)
    {
        EvalMetric Mean(Func<EvalCaseRetrieval, double?> selector)
        {
            var values = cases.Select(c => selector(c.Retrieval!)).OfType<double>().ToArray();
            return new(values.Length == 0 ? null : Math.Round(values.Average(), 4), values.Length);
        }
        return new(2, Mean(c => c.Ranking?.RecallAtK), Mean(c => c.Ranking?.RrAtK),
            Mean(c => c.Final.SourceCoverage), Mean(c => c.Final.FactCoverage),
            Mean(c => c.RecoveryCoverage), Mean(c => c.RefusalCorrect is bool correct ? correct ? 1 : 0 : null));
    }
}
