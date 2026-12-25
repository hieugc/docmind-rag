using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class DocumentTextPostProcessorTests
{
    [Fact]
    public void RepairsSupportedBreaksWithoutRewritingStructuredContentOrCompounds()
    {
        const string protectedText = """
            real-
            time and space-
            time. Đặng 𠮷 日本語
            - informa-
            tion
            | informa-
            tion |
            ````text
            ```
            informa-
            tion
            ````
            ~~~
            informa-
            tion
            ~~~
            $$
            informa-
            tion
            $$
            """;
        var text = "informa-\ntion and imple-\nmentation\n" + protectedText;
        Assert.Equal("information and implementation\n" + protectedText,
            DocumentTextPostProcessor.RepairProse(text, new HashSet<string> { "implementation" }));
    }

    [Fact]
    public void RepeatedNumbersCannotEraseEntirePagesOrRepeatVotesOnOnePage()
    {
        var heights = Enumerable.Range(1, 3).ToDictionary(page => page, _ => (0d, 100d));
        var only = heights.Keys.Select(p => new ParsedSegment($"Part {p}", p, null,
            SourceMeta: new(Page: p, Bbox: [1, 93, 80, 99]))).ToArray();
        Assert.Equal(only, DocumentTextPostProcessor.NormalizeLayout(only, heights));
        var once = new ParsedSegment("Special", 1, null, SourceMeta: new(Page: 1, Bbox: [1, 2, 80, 6]));
        var all = new[] { once, once, once, new ParsedSegment("Body", 1, null) };
        Assert.Equal(all, DocumentTextPostProcessor.NormalizeLayout(all, heights));
    }

    [Fact]
    public void DuplicatesNeedMatchingVisibleRegionPageAndText()
    {
        var native = new ParsedSegment("Alpha  beta", 1, null, SourceMeta: new(Page: 1, Bbox: [1, 2, 20, 30]));
        var ocr = new ParsedSegment("Alpha\nbeta", 1, null, IsOcr: true, SourceMeta: new(Page: 1, Bbox: [0, 0, 40, 40]));
        Assert.True(DocumentTextPostProcessor.DuplicatesNative(ocr, [native]));
        Assert.False(DocumentTextPostProcessor.DuplicatesNative(ocr with { PageNumber = 2 }, [native]));
        Assert.False(DocumentTextPostProcessor.DuplicatesNative(ocr with { Text = "Alpha gamma" }, [native]));
        Assert.False(DocumentTextPostProcessor.DuplicatesNative(ocr with { SourceMeta = new(Page: 1, Bbox: [41, 0, 80, 40]) }, [native]));
    }

    [Fact]
    public void ReOcrAppliesOnlyTheOriginalLayoutPolicy()
    {
        var image = new OcrPageImageData([], "image/png", new(Page: 3, ExtractionMethod: DocumentTextPostProcessor.LayoutOcr));
        var result = new OcrResult("informa-\ntion", 0.5);
        var layout = OcrPageProcessor.ToSegment(result, image, 3)!;
        Assert.Equal("information", layout.Text);
        Assert.True(layout.NeedsReview);
        Assert.Equal(result.MarkdownText, OcrPageProcessor.ToSegment(result, image with { SourceMeta = null }, 3)!.Text);
        Assert.Null(OcrPageProcessor.ToSegment(new OcrResult("..::..", 0.9), image, 3));
    }

    [Fact]
    public void ConsolidatesAdjacentShortOcrProse_WhilePreservingFiguresAndTables()
    {
        var proseA = new ParsedSegment("# Newsletter", 1, "Page 1 — title", IsOcr: true, OcrConfidence: 0.9, NeedsReview: false,
            SourceMeta: new(Page: 1, RegionType: "title"));
        var proseB = new ParsedSegment("Short intro sentence.", 1, "Page 1 — plain_text", IsOcr: true, OcrConfidence: 0.72, NeedsReview: true,
            SourceMeta: new(Page: 1, RegionType: "plain_text"));
        var figure = new ParsedSegment("Diagram caption", 1, "Page 1 — Figure 1", IsOcr: true, OcrConfidence: 0.95, NeedsReview: false,
            SourceMeta: new(Page: 1, FigureIndex: 1, RegionType: "figure"));
        var speck = new ParsedSegment("...", 1, "Page 1 — plain_text", IsOcr: true, OcrConfidence: 0.7, NeedsReview: true,
            SourceMeta: new(Page: 1, RegionType: "plain_text"));

        var merged = DocumentIngestionService.ConsolidateSegmentsForChunking([proseA, proseB, speck, figure], maxChars: 800);
        Assert.Equal(2, merged.Count);
        Assert.Equal("# Newsletter\n\nShort intro sentence.", merged[0].Text);
        Assert.Equal(0.72, merged[0].OcrConfidence);
        Assert.True(merged[0].NeedsReview);
        Assert.Equal("Diagram caption", merged[1].Text);
        Assert.Equal(1, merged[1].SourceMeta?.FigureIndex);
    }
}
