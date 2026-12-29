using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class ReciprocalRankFusionTests
{
    [Theory]
    [InlineData(0.01, 0.005, 1)]
    [InlineData(0.50, 0.49, 2)]
    [InlineData(0.51, 0.50, 3)]
    public void DiverseTopReservesSlotsOnlyForCompetitiveSources(double next, double third, int sources)
    {
        var target = Guid.NewGuid();
        double[] scores = [1, 0.95, 0.9, next, third, 0.002, 0.001];
        var ranked = scores.Select((score, i) => new RetrievalResult(Guid.NewGuid(),
            i < 3 ? target : Guid.NewGuid(), "test", i, "x", null, null, 0, 0, score)).ToArray();

        var hits = ReciprocalRankFusion.DiverseTop(ranked, 3);

        Assert.Equal(3, hits.Count);
        Assert.Equal(sources, hits.Select(h => h.DocumentId).Distinct().Count());
        Assert.Equal(ranked.Take(4 - sources).Concat(ranked.Skip(3).Take(sources - 1)), hits);
    }

    [Fact]
    public void FuseKeepsDualChannelHitsOverWeakSingleChannelDocuments()
    {
        var target = Guid.NewGuid();
        var hits = Enumerable.Range(0, 7).Select(i => new RetrievalResult(Guid.NewGuid(),
            i < 3 ? target : Guid.NewGuid(), "test", i, "x", null, null, 1, 1, 0)).ToArray();
        var fused = ReciprocalRankFusion.Fuse(hits, hits[..3], 3);
        Assert.Equal(hits[..3].Select(h => h.ChunkId), fused.Select(h => h.ChunkId));
    }

    [Fact]
    public void Fuse_BoostsDocumentsPresentInBothVectorAndLexicalResults()
    {
        var sharedId = Guid.NewGuid();
        var vectorOnlyId = Guid.NewGuid();
        var lexicalOnlyId = Guid.NewGuid();
        var docId = Guid.NewGuid();

        var vectorHits = new List<RetrievalResult>
        {
            new(vectorOnlyId, docId, "a.md", 0, "vector only", null, null, 0.95, 0, 0),
            new(sharedId, docId, "a.md", 1, "shared match", null, null, 0.88, 0, 0)
        };

        var lexicalHits = new List<RetrievalResult>
        {
            new(lexicalOnlyId, docId, "a.md", 2, "lexical only", null, null, 0, 0.90, 0),
            new(sharedId, docId, "a.md", 1, "shared match", null, null, 0, 0.82, 0)
        };

        var fused = ReciprocalRankFusion.Fuse(vectorHits, lexicalHits, topK: 3);

        Assert.Equal(3, fused.Count);
        Assert.Equal(sharedId, fused[0].ChunkId);
        Assert.True(fused[0].VectorScore > 0);
        Assert.True(fused[0].LexicalScore > 0);
    }

    [Fact]
    public void Fuse_AppliesDocumentBoostsAndCustomVectorLexicalWeights()
    {
        var boostedDoc = Guid.NewGuid();
        var distractorDoc = Guid.NewGuid();
        var targetChunk = Guid.NewGuid();
        var distractorChunk = Guid.NewGuid();

        var vectorHits = new List<RetrievalResult>
        {
            new(distractorChunk, distractorDoc, "noise.md", 0, "noise", null, null, 0.85, 0, 0),
            new(targetChunk, boostedDoc, "target.md", 0, "target", null, null, 0.84, 0, 0)
        };
        var lexicalHits = new List<RetrievalResult>
        {
            new(distractorChunk, distractorDoc, "noise.md", 0, "noise", null, null, 0, 0.90, 0)
        };

        var boosts = new Dictionary<Guid, double> { [boostedDoc] = 0.95 };
        var fused = ReciprocalRankFusion.Fuse(
            vectorHits,
            lexicalHits,
            topK: 2,
            vectorWeight: 1.0,
            lexicalWeight: 0.4,
            documentBoosts: boosts);

        Assert.Equal(2, fused.Count);
        Assert.Equal(targetChunk, fused[0].ChunkId);
    }
}
