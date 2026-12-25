using DocMind.Application.Abstractions;
using DocMind.Application.Services;

namespace DocMind.UnitTests;

public sealed class LayoutVisionChunkerTests
{
    [Theory]
    [InlineData("$$\n", "\n$$")]
    [InlineData("```text\n", "\n```")]
    public void OversizedAtomicBlocksRemainIntact(string start, string end)
    {
        var text = start + new string('x', 200) + end;
        var chunks = new MarkdownAwareTextChunker().Chunk([new ParsedSegment(text, 1, null)], 80, 0);
        Assert.Equal(text, Assert.Single(chunks).Content);
    }

    [Fact]
    public void HtmlTablesSplitOnRowsAndRepeatHeaders()
    {
        const string header = "<thead><tr><th>Name</th><th>Value</th></tr></thead>";
        var rows = Enumerable.Range(0, 8).Select(i => $"<tr><td>Region {i}</td><td>{i}</td></tr>").ToArray();
        var table = "<table>" + header + "<tbody>" + string.Concat(rows) + "</tbody></table>";
        var chunks = new MarkdownAwareTextChunker().Chunk([new ParsedSegment(table, 2, null)], 180, 0);
        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c =>
        {
            Assert.StartsWith("<table>", c.Content);
            Assert.EndsWith("</table>", c.Content);
            Assert.Contains(header, c.Content);
        });
        Assert.All(rows, row => Assert.Single(chunks, c => c.Content.Contains(row, StringComparison.Ordinal)));
    }
}
