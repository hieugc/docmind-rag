using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class ReciprocalRankFusionTests
{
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
}
