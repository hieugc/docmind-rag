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
    }
}
