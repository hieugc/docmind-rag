using DocMind.Application.Abstractions;
using DocMind.Application.Services;

namespace DocMind.UnitTests;

public sealed class RecursiveTextChunkerTests
{
    [Fact]
    public void Chunk_SplitsLongSegmentWithOverlap_AndPreservesMetadata()
    {
        var chunker = new RecursiveTextChunker();
        var sentence = "DocMind uses PostgreSQL pgvector and Reciprocal Rank Fusion for hybrid retrieval. ";
        var longText = string.Concat(Enumerable.Repeat(sentence, 15));

        var segments = new[] { new ParsedSegment(longText, PageNumber: 3, SectionTitle: "Architecture") };
        var chunks = chunker.Chunk(segments, maxChars: 250, overlapChars: 50);

        Assert.True(chunks.Count > 2);
        Assert.All(chunks, c =>
        {
            Assert.True(c.Content.Length <= 250);
            Assert.Equal(3, c.PageNumber);
            Assert.Equal("Architecture", c.SectionTitle);
            Assert.True(c.TokenEstimate > 0);
        });
    }

    [Fact]
    public void Chunk_IgnoresWhitespaceOnlySegments()
    {
        var chunker = new RecursiveTextChunker();
        var chunks = chunker.Chunk([new ParsedSegment("   \n\t  ", null, null)]);
        Assert.Empty(chunks);
    }
}
