using DocMind.Application.Services;

namespace DocMind.UnitTests;

public sealed class OcrQualityValidatorTests
{
    [Fact]
    public void Validate_DetectsRepetitionLoopTableDefectsFormulaUnbalanceAndRefusals()
    {
        var loop = string.Join('\n', Enumerable.Repeat("Revenue in Q3 reached 120 million USD.", 4));
        var loopRes = OcrQualityValidator.Validate(loop, "plain_text", 0.98, 0.75);
        Assert.False(loopRes.IsValid);
        Assert.Equal("RepetitionLoop", loopRes.FailureReason);
        Assert.True(loopRes.ForceNeedsReview);
        Assert.True(loopRes.AdjustedConfidence < 0.75);

        var brokenHtml = OcrQualityValidator.Validate("<table><tr><td>Col1<td>Col2", "table", 0.95, 0.75);
        Assert.False(brokenHtml.IsValid);
        Assert.Equal("MalformedHtmlTable", brokenHtml.FailureReason);

        var validHtml = OcrQualityValidator.Validate("<table><tr><th>A</th><th>B</th></tr><tr><td>1</td><td>2</td></tr></table>", "table", 0.95, 0.75);
        Assert.True(validHtml.IsValid);

        var brokenFormula = OcrQualityValidator.Validate("$$E = mc^2", "isolate_formula", 0.96, 0.75);
        Assert.False(brokenFormula.IsValid);
        Assert.Equal("UnbalancedFormula", brokenFormula.FailureReason);

        var validFormula = OcrQualityValidator.Validate("$$\\begin{aligned}x &= 1\\end{aligned}$$", "isolate_formula", 0.96, 0.75);
        Assert.True(validFormula.IsValid);

        var refusal = OcrQualityValidator.Validate("Sorry, I cannot transcribe this blurry region.", "plain_text", 0.91, 0.75);
        Assert.False(refusal.IsValid);
        Assert.Equal("RefusalBoilerplate", refusal.FailureReason);
    }
}
