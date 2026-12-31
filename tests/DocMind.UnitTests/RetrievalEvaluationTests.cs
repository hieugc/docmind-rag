using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class RetrievalEvaluationTests
{
    private readonly Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();

    private static RetrievalResult Quote(Guid id, int index = 0, string content = "SKU-100 per unit")
        => new(Guid.NewGuid(), id, "quote.pdf", index, content, null, 1, 0, 0, 0);

    private RetrievalEvaluation Scorer(params EvalSource[] sources)
        => new(new("Compare SKU-100", "quote.pdf", [], RequiredSources: sources),
            3, new Dictionary<Guid, int> { [a] = 1, [b] = 1, [c] = 2 });

    [Fact]
    public void CutoffAppliesAfterDeduplicationAndCountsDistinctDocumentVersions()
    {
        var a1 = Quote(a);
        var a2 = Quote(a, 1);
        var b1 = Quote(b);
        var c1 = Quote(c);
        var trace = new RetrievalTrace();
        trace.Record("search_documents", [a1, a2, b1, c1], [a1, a1, a2, b1, c1]);
        var score = Scorer(new(a, 1), new(b, 1), new(c, 2)).Score(trace, [a1, a2, b1, c1], null);
        Assert.Equal(2d / 3, score.Ranking!.RecallAtK);
        Assert.Equal([a1.ChunkId, a2.ChunkId, b1.ChunkId], score.Ranking.Direct.ChunkIds);
        var onlyC = Scorer(new EvalSource(c, 2)).Score(trace, [c1], null);
        Assert.False(onlyC.Ranking!.HitAtK);
        Assert.Equal(0, onlyC.Ranking.RrAtK);
        Assert.Equal(1, onlyC.Final.SourceCoverage);
        var stale = Scorer(new EvalSource(c, 1)).Score(trace, [c1], null);
        Assert.Equal(0, stale.Final.SourceCoverage);
        Assert.Equal(1d / 3, Scorer(new EvalSource(b, 1)).Score(trace, [b1], null).Ranking!.RrAtK);
    }

    [Fact]
    public void ExpansionAddsVatAtTheExpectedLocationWithoutChangingDirectRank()
    {
        var a1 = Quote(a);
        var b1 = Quote(b);
        var c1 = Quote(c);
        var c2 = Quote(c, 1, "VAT 8%");
        var trace = new RetrievalTrace();
        trace.Record("search_documents", [a1, b1, c2, c1], [a1, b1, c1]);
        var score = Scorer(new(a, 1), new(b, 1), new(c, 2, [new("VAT 8%", c2.ChunkId, 1)]))
            .Score(trace, [a1, b1, c2, c1], null);
        Assert.Equal(1, score.Ranking!.RecallAtK);
        Assert.Equal(0, score.Ranking.Direct.FactCoverage);
        Assert.Equal(1, score.Final.SourceCoverage);
        Assert.Equal(1, score.Final.FactCoverage);
        Assert.Null(score.RecoveryCoverage);
        Assert.Equal(c1.ChunkId, score.Ranking.Direct.ChunkIds.Last());
        var wrongPage = Scorer(new EvalSource(c, 2, [new("VAT 8%", c2.ChunkId, 2)]))
            .Score(trace, [c2], null);
        Assert.Equal(0, wrongPage.Final.FactCoverage);
    }

    [Fact]
    public void SheetRowAndXmlLocationsMustMatchTheSameEvidenceAsTheText()
    {
        var a1 = Quote(a) with { SourceMeta = new(Sheet: "bid", RowStart: 5, RowEnd: 8) };
        var b1 = Quote(b) with { SourceMeta = new(Xpath: "/bid/price") };
        var trace = new RetrievalTrace();
        trace.Record("search_documents", [a1, b1], [a1, b1]);
        var score = Scorer(new(a, 1, [new("SKU-100", Sheet: "bid", Row: 8), new("unit", Sheet: "bid", Row: 9)]),
            new(b, 1, [new("SKU-100", Xpath: "/bid/price"), new("unit", Xpath: "/bid/date")]))
            .Score(trace, [a1, b1], null);
        Assert.Equal(0.5, score.Final.FactCoverage);
    }

    [Fact]
    public void MixedPlanReportsEachSearchSeparatelyAndNeverRanksTableOverviewOrRecoveredEvidence()
    {
        var a1 = Quote(a);
        var b1 = Quote(b);
        var c1 = Quote(c);
        var trace = new RetrievalTrace();
        trace.Record("query_tables", [a1]);
        trace.Record("get_document_overview", [a1]);
        trace.Record("search_documents", [], []);
        trace.Record("search_documents", [b1], [b1]);
        trace.Recover([a1, b1], [c1]);
        var score = Scorer(new(a, 1), new(b, 1), new(c, 2, [new("VAT")])).Score(trace, [a1, b1, c1], null);
        Assert.Equal(1d / 3, score.Ranking!.RecallAtK);
        Assert.Equal(2d / 3, score.BeforeRecovery.SourceCoverage);
        Assert.Equal(1, score.Final.SourceCoverage);
        Assert.Equal(1, score.RecoveryCoverage);
        Assert.Equal(0, score.Final.FactCoverage);
        Assert.Equal([1, 2, 3, 4, 5], score.Steps.Select(step => step.Step));
        Assert.Equal([1, 1, 1, 1, 2], score.Steps.Select(step => step.Round));
        Assert.Equal(new double?[] { null, null, 0, 1, null }, score.Steps.Select(s => s.Ranking?.RrAtK));
    }
}
