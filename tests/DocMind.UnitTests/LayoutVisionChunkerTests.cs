using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;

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

    [Fact]
    public void FencedDenseHtmlTableUnwrapsAndSplitsPreservingBbox()
    {
        const string header = "<thead><tr><th>Line</th><th>Description</th><th>Amount</th></tr></thead>";
        var rows = Enumerable.Range(1, 60)
            .Select(i => $"<tr><td>{i}</td><td>Form 1040 Schedule line {i} tax entry description</td><td>${i * 100}.00</td></tr>");
        var fenced = "```html\n<table>" + header + "<tbody>" + string.Concat(rows) + "</tbody></table>\n```";
        var meta = new DocumentSourceMeta(Page: 2, Bbox: [12, 24, 92, 96], ExtractionMethod: "LayoutDecoupledVision", RegionType: "table");
        var segment = new ParsedSegment(fenced, PageNumber: 2, SectionTitle: "Page 2 — table", IsOcr: true, OcrConfidence: 0.94, SourceMeta: meta);

        var chunks = new MarkdownAwareTextChunker().Chunk([segment], maxChars: 800, overlapChars: 150);

        Assert.True(chunks.Count > 3);
        Assert.All(chunks, chunk =>
        {
            Assert.DoesNotContain("```", chunk.Content, StringComparison.Ordinal);
            Assert.StartsWith("<table", chunk.Content, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("</table>", chunk.Content, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(header, chunk.Content, StringComparison.Ordinal);
            Assert.Equal(2, chunk.PageNumber);
            Assert.Equal("Page 2 — table", chunk.SectionTitle);
            Assert.Equal([12d, 24d, 92d, 96d], chunk.SourceMeta?.Bbox);
        });
    }

    [Fact]
    public void HeaderlessTdOnlyHtmlTableRepeatsFirstRowHeader()
    {
        const string firstRow = "<tr><td>Code</td><td>Label</td></tr>";
        var rows = Enumerable.Range(1, 10).Select(i => $"<tr><td>R{i}</td><td>Entry row {i}</td></tr>").ToArray();
        var table = "<table><tbody>" + firstRow + string.Concat(rows) + "</tbody></table>";

        var chunks = new MarkdownAwareTextChunker().Chunk([new ParsedSegment(table, 1, "Table")], maxChars: 180, overlapChars: 0);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c =>
        {
            Assert.StartsWith("<table>", c.Content, StringComparison.Ordinal);
            Assert.EndsWith("</table>", c.Content, StringComparison.Ordinal);
            Assert.Contains(firstRow, c.Content, StringComparison.Ordinal);
        });
        Assert.All(rows, row => Assert.Single(chunks, c => c.Content.Contains(row, StringComparison.Ordinal)));
    }

    [Fact]
    public void OversizedSingleHtmlTableRowSplitsCleanly()
    {
        const string header = "<thead><tr><th>Field</th><th>Value</th></tr></thead>";
        var hugeCell = string.Join(' ', Enumerable.Range(1, 60).Select(i => $"Clause_{i:00}_content"));
        var table = $"<table>{header}<tbody><tr><td>Main</td><td>{hugeCell}</td></tr></tbody></table>";

        var chunks = new MarkdownAwareTextChunker().Chunk([new ParsedSegment(table, 3, "Page 3 — table")], maxChars: 350, overlapChars: 0);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c =>
        {
            Assert.StartsWith("<table", c.Content, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("</table>", c.Content, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(header, c.Content, StringComparison.Ordinal);
            Assert.True(c.Content.Length <= 350, $"Expected chunk <= 350 chars, got {c.Content.Length}");
        });
    }

    [Fact]
    public void CrossPageTablesWithMatchingColumnsLinkMetadataWithoutShiftingBbox()
    {
        var p1Table = "<table><thead><tr><th>Code</th><th>Rate</th><th>Notes</th></tr></thead><tbody><tr><td>A1</td><td>10%</td><td>Part 1</td></tr></tbody></table>";
        var p2Table = "<table><thead><tr><th>Code</th><th>Rate</th><th>Notes</th></tr></thead><tbody><tr><td>B2</td><td>20%</td><td>Part 2</td></tr></tbody></table>";
        var seg1 = new ParsedSegment(p1Table, PageNumber: 1, SectionTitle: "Page 1 — table", IsOcr: true, OcrConfidence: 0.95,
            SourceMeta: new DocumentSourceMeta(Page: 1, Bbox: [10, 60, 90, 95], ExtractionMethod: "LayoutDecoupledVision", RegionType: "table"));
        var seg2 = new ParsedSegment(p2Table, PageNumber: 2, SectionTitle: "Page 2 — table", IsOcr: true, OcrConfidence: 0.95,
            SourceMeta: new DocumentSourceMeta(Page: 2, Bbox: [10, 5, 90, 42], ExtractionMethod: "LayoutDecoupledVision", RegionType: "table"));

        var linked = DocumentIngestionService.ConsolidateSegmentsForChunking([seg1, seg2], maxChars: 800);

        Assert.Equal(2, linked.Count);
        Assert.Equal(1, linked[0].PageNumber);
        Assert.Equal(2, linked[1].PageNumber);
        Assert.Equal([10d, 60d, 90d, 95d], linked[0].SourceMeta?.Bbox);
        Assert.Equal([10d, 5d, 90d, 42d], linked[1].SourceMeta?.Bbox);
        Assert.Equal(linked[0].SectionTitle, linked[1].SectionTitle);
        Assert.Contains("Pages 1", linked[0].SectionTitle, StringComparison.Ordinal);
        Assert.NotNull(linked[0].TreePath);
        Assert.Equal(linked[0].TreePath![^1].Key, linked[1].TreePath![^1].Key);
    }

    [Fact]
    public void CrossPageTablesWithMismatchedColumnsDoNotLink()
    {
        var p1Table = "<table><thead><tr><th>A</th><th>B</th></tr></thead><tbody><tr><td>1</td><td>2</td></tr></tbody></table>";
        var p2Table = "<table><thead><tr><th>A</th><th>B</th><th>C</th></tr></thead><tbody><tr><td>1</td><td>2</td><td>3</td></tr></tbody></table>";
        var seg1 = new ParsedSegment(p1Table, PageNumber: 1, SectionTitle: "Page 1 — table", IsOcr: true);
        var seg2 = new ParsedSegment(p2Table, PageNumber: 2, SectionTitle: "Page 2 — table", IsOcr: true);

        var linked = DocumentIngestionService.ConsolidateSegmentsForChunking([seg1, seg2], maxChars: 800);

        Assert.Equal(2, linked.Count);
        Assert.Equal("Page 1 — table", linked[0].SectionTitle);
        Assert.Equal("Page 2 — table", linked[1].SectionTitle);
    }

    [Fact]
    public void OversizedFencedCodeBlock_SplitsIntoBoundedChunks()
    {
        var chunker = new MarkdownAwareTextChunker();
        var codeBody = string.Join('\n', Enumerable.Range(1, 80).Select(i => $"var line{i} = \"value_{i}_padding_text\";"));
        var md = $"# Spec\n\n```csharp\n{codeBody}\n```";
        var chunks = chunker.Chunk([new ParsedSegment(md, PageNumber: 1, SectionTitle: "Spec")], maxChars: 300, overlapChars: 50);

        Assert.True(chunks.Count > 1, $"Expected oversized code block to split, got {chunks.Count} chunk(s).");
        Assert.All(chunks, c => Assert.True(c.Content.Length <= 400, $"Chunk too large: {c.Content.Length}"));
    }

    [Fact]
    public void OversizedHtmlCellWithSurrogatePairs_CompletesWithoutHanging()
    {
        var chunker = new MarkdownAwareTextChunker();
        var emojis = string.Concat(Enumerable.Repeat("😀🎉", 40));
        var html = $"<table><thead><tr><th>ColA</th><th>ColB</th></tr></thead><tbody><tr><td>{emojis}</td><td>LongColBTextForBudgetPressure</td></tr></tbody></table>";
        var chunks = chunker.Chunk([new ParsedSegment(html, PageNumber: 1, SectionTitle: null)], maxChars: 80, overlapChars: 10);

        Assert.NotEmpty(chunks);
    }
}
