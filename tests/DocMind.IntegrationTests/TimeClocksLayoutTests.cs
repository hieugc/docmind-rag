using DocMind.Application.Services;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using Microsoft.Extensions.Options;

namespace DocMind.IntegrationTests;

public sealed class TimeClocksLayoutTests
{
    private const string Fixture = "DOCMIND_TEST_TIME_CLOCKS_PDF";

    private sealed class LocalPdfFactAttribute : FactAttribute
    {
        public LocalPdfFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Fixture)))
                Skip = $"Set {Fixture} to the local eight-page sample.";
        }
    }

    // Never attach the source file or its extracted text to test output.
    [LocalPdfFact]
    public async Task SearchableScansKeepBothArticlesAndTheirOwnPageRegions()
    {
        var parser = new PdfDocumentParser(new MockOcrService(), options: Options.Create(
            new IngestionOptions()));
        await using var stream = File.OpenRead(Environment.GetEnvironmentVariable(Fixture)!);
        var segments = await parser.ParseAsync(stream, "sample.pdf");
        var chunks = new MarkdownAwareTextChunker().Chunk(segments);
        Assert.Equal(Enumerable.Range(1, 8), chunks.Select(c => c.PageNumber.GetValueOrDefault()).Distinct());
        Assert.True(chunks.All(c => !c.IsOcr && c.PageNumber == c.SourceMeta?.Page && c.SourceMeta?.Bbox?.Count == 4));
        Assert.True(chunks.All(c => !c.Content.Contains("Communications\nof\nthe ACM", StringComparison.Ordinal)));
        var first = segments.Where(s => s.PageNumber == 1).ToArray();
        var title = Array.FindIndex(first, s => s.Text.Contains("Time, Clocks"));
        var author = Array.FindIndex(first, s => s.Text.Contains("Leslie Lamport"));
        var intro = Array.FindIndex(first, s => s.Text.Contains("Introduction"));
        Assert.True(title >= 0 && author > title && intro > author + 1);
        var figures = segments.Where(s => s.PageNumber == 2 && s.Text.StartsWith("Fig.", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, figures.Length);
        Assert.True(figures.All(f => f.NeedsReview && f.SourceMeta?.FigureUrl is null));
        Assert.True(figures[0].SourceMeta!.Bbox![2] < figures[1].SourceMeta!.Bbox![0]);

        var last = chunks.Where(c => c.PageNumber == 8).ToArray();
        var references = Array.FindIndex(last, c => c.Content.Contains("References"));
        var secondArticle = Array.FindIndex(last, c => c.Content.Contains("Lisp"));
        Assert.True(references >= 0 && secondArticle > references);
        // A single crossing block, or a late return to the left column, fails the fixture.
        var left = last.TakeWhile(c => c.SourceMeta!.Bbox![2] < 306).Count();
        Assert.InRange(left, references + 1, secondArticle);
        Assert.True(last.Skip(left).All(c => c.SourceMeta!.Bbox![0] > 306));
    }
}
