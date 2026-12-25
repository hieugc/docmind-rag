using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class AdaptivePdfAndChunkerTests
{
    [Fact]
    public void MarkdownChunker_KeepsPlaceholderRowsUnderTheOriginalTableHeader()
    {
        const string header = "| Name | Value |\n| --- | --- |";
        const string placeholder = "| --- | --- |";
        const string data = "| North | 12 |";
        var table = $"{header}\n{data}\n{placeholder}\n| South | 22 |";
        var chunks = new MarkdownAwareTextChunker().Chunk(
            [new ParsedSegment(table, 1, "Table")], maxChars: 49, overlapChars: 0);

        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, chunk => Assert.StartsWith(header, chunk.Content));
        Assert.Equal($"{header}\n{placeholder}", chunks[1].Content);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("```\n", "\n```")]
    public void MarkdownChunker_DoesNotSplitSupplementaryCharacters(string prefix, string suffix)
    {
        // The character starts one UTF-16 unit before the budget boundary.
        const string character = "𠮷";
        var content = prefix + new string('a', 7 - prefix.Length) + character + new string('b', 12) + suffix;
        var chunks = new MarkdownAwareTextChunker().Chunk(
            [new ParsedSegment(content, 1, "Text")], maxChars: 8, overlapChars: 0);

        Assert.Contains(chunks, chunk => chunk.Content.Contains(character, StringComparison.Ordinal));
        if (prefix.Length == 0)
            Assert.All(chunks, chunk => Assert.InRange(chunk.Content.Length, 1, 8));
        else
            Assert.Equal(content, Assert.Single(chunks).Content);
        Assert.All(chunks, chunk => Assert.DoesNotContain(Rune.ReplacementChar, chunk.Content.EnumerateRunes().ToArray()));
    }

    [Fact]
    public void MarkdownChunker_PreservesLongFenceAndInternalWhitespace()
    {
        const string block = "````python\n    def hello():  \n\n\n        return 1\n```\n    hello()\n````";
        var chunks = new MarkdownAwareTextChunker().Chunk(
            [new ParsedSegment(block, 3, "Fence")], maxChars: 200, overlapChars: 20);

        Assert.Equal(block, Assert.Single(chunks).Content);
    }

    [Fact]
    public void MarkdownChunker_OversizedTableRowKeepsHeaderAndSourceMetadata()
    {
        const string header = "| Term | Value |\n| --- | --- |";
        var value = new string('j', 120);
        var meta = new DocumentSourceMeta(Page: 8, Bbox: [1, 2, 20, 30]);
        var chunks = new MarkdownAwareTextChunker().Chunk(
            [new ParsedSegment($"{header}\n| Nhật | {value} |", 8, "Page 8", true, 0.6, true, meta)],
            maxChars: 70, overlapChars: 4);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk =>
        {
            Assert.StartsWith(header, chunk.Content);
            Assert.InRange(chunk.Content.Length, 1, 70);
            Assert.Equal(8, chunk.PageNumber);
            Assert.Equal(meta, chunk.SourceMeta);
            Assert.Equal(0.6, chunk.OcrConfidence);
            Assert.True(chunk.IsOcr && chunk.NeedsReview);
        });
        Assert.Equal(value.Length, chunks.Sum(chunk => chunk.Content.Count(c => c == 'j')));
    }

    [Fact]
    public void MarkdownChunker_KeepsCompleteTableEvenWhenItsHeadingDoesNotFit()
    {
        const string table = "| Region | Count |\n| --- | --- |\n| North | 11 |\n| South | 12 |";
        var chunks = new MarkdownAwareTextChunker().Chunk(
            [new ParsedSegment($"## Metrics\n\n{table}", 1, "Table")], maxChars: table.Length, overlapChars: 5);

        Assert.Equal(table, Assert.Single(chunks, chunk => chunk.Content.Contains("| Region | Count |")).Content);
    }

    [Fact]
    public void MarkdownChunker_SplitsCjkProseAtPunctuationAndCarriesHeading()
    {
        const string heading = "## Tóm tắt";
        const string first = "アップロードした資料はノートブックに保存されます。";
        const string second = "引用付きの回答を表示して、参照したページを確認できます。";
        var chunks = new MarkdownAwareTextChunker().Chunk(
            [new ParsedSegment($"{heading}\n\n{first}{second}", 1, "Prose")],
            maxChars: 48, overlapChars: 0);

        Assert.Equal(new[] { $"{heading}\n\n{first}", $"{heading}\n\n{second}" },
            chunks.Select(chunk => chunk.Content));
    }

    [Fact]
    public void MarkdownChunker_SplitsLongTable_AndRepeatsHeaderInEveryChunk()
    {
        var table = """
            ## Metrics

            | Region | Revenue | Status |
            |---|---|---|
            | North-01 | 1000 | Active |
            | North-02 | 2000 | Active |
            | South-01 | 3000 | Active |
            | South-02 | 4000 | Active |
            | West-01 | 5000 | Active |
            | West-02 | 6000 | Active |
            """;

        var chunker = new MarkdownAwareTextChunker();
        var chunks = chunker.Chunk([new ParsedSegment(table, PageNumber: 1, SectionTitle: "Page 1")], maxChars: 180, overlapChars: 30);

        Assert.True(chunks.Count >= 2);
        Assert.All(chunks, c =>
        {
            Assert.True(c.Content.Length <= 180);
            Assert.Contains("| Region | Revenue | Status |", c.Content);
            Assert.Contains("|---|---|---|", c.Content);
        });
    }

    [Fact]
    public void MarkdownChunker_KeepsDisplayMathBlockIntact()
    {
        var md = """
            ## Theorem

            We define the physical clock bound carefully before proving the inequality below.

            $$
            C_i(t) \le C_q(t_1) + (1 + \kappa)(t - t_1)
            $$

            This bound holds for all processes in the strongly connected graph.
            """;

        var chunker = new MarkdownAwareTextChunker();
        var chunks = chunker.Chunk([new ParsedSegment(md, PageNumber: 7, SectionTitle: "Page 7 (OCR)")], maxChars: 160, overlapChars: 20);

        var mathChunk = Assert.Single(chunks, c => c.Content.Contains("C_q(t_1)"));
        Assert.Contains("$$", mathChunk.Content);
        Assert.Equal(2, mathChunk.Content.Split("$$").Length - 1); // Không bị cắt đôi khối $$...$$
    }
}
