using DocMind.Application.Abstractions;
using DocMind.Application.Services;

namespace DocMind.UnitTests;

public sealed class LayoutReadingOrderTests
{
    [Fact]
    public void TwoColumnsReadLeftColumnBeforeRightAndStripNoise()
    {
        var title = new LayoutRegion("title", 0, 0, 100, 10);
        var left1 = new LayoutRegion("plain_text", 0, 20, 45, 40);
        var left2 = new LayoutRegion("plain_text", 0, 42, 45, 70);
        var right1 = new LayoutRegion("plain_text", 55, 20, 100, 50);
        var right2 = new LayoutRegion("plain_text", 55, 52, 100, 70);
        var noise = new LayoutRegion("footer", 0, 90, 100, 100);
        Assert.Equal(new[] { title, left1, left2, right1, right2 },
            XyCutReadingOrder.Sort([right2, noise, left2, title, right1, left1]));
    }

    [Fact]
    public void CaptionFollowsNearestFigure()
    {
        var figure = new LayoutRegion("figure", 0, 0, 40, 40);
        var caption = new LayoutRegion("figure_caption", 0, 41, 40, 45);
        var text = new LayoutRegion("plain_text", 50, 0, 100, 50);
        Assert.Equal(new[] { figure, caption, text }, XyCutReadingOrder.Sort([text, caption, figure]));
    }

    [Fact]
    public void HtmlTableRepeatsHeaderAndKeepsRowsAtomic()
    {
        var header = "<thead><tr><th>Value</th></tr></thead>";
        var rows = Enumerable.Range(1, 8).Select(i => $"<tr><td>Value {i}</td></tr>").ToArray();
        var chunks = new MarkdownAwareTextChunker().Chunk([new ParsedSegment(
            "<table>" + header + "<tbody>" + string.Concat(rows) + "</tbody></table>", 1, null)], 130, 0);
        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.Contains(header, c.Content));
        foreach (var row in rows) Assert.Single(chunks, c => c.Content.Contains(row));
    }
}
