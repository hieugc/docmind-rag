using DocMind.Application.Services;

namespace DocMind.UnitTests;

public sealed class LlmJsonExtractorTests
{
    [Theory]
    [InlineData("{\"test\":true}", "{\"test\":true}")]
    [InlineData("```json\n{\"test\":true}\n```", "{\"test\":true}")]
    [InlineData("Answer follows {pending} {\"test\":true} but } is only prose.", "{\"test\":true}")]
    [InlineData("[context] {\"nested\":[{\"a\":\"[}]\"}]} trailing [", "{\"nested\":[{\"a\":\"[}]\"}]}")]
    public void ObjectPayloadSurvivesFormatting(string raw, string expected)
        => Assert.Equal(expected, LlmJsonExtractor.TryExtractObject(raw));

    [Theory]
    [InlineData("[0,1,2]", "[0,1,2]")]
    [InlineData("References [9] precede the answer.\n```JSON\r\n[2,0,1]\r\n```\r\nNotes: ]", "[2,0,1]")]
    [InlineData("Ranking: [\"closing ] and }\",{\"child\":[1]}] stray ] [", "[\"closing ] and }\",{\"child\":[1]}]")]
    public void ArrayPayloadSurvivesFormatting(string raw, string expected)
        => Assert.Equal(expected, LlmJsonExtractor.TryExtractArray(raw));

    [Fact]
    public void QuotesAndBackslashesDoNotChangeDelimiterDepth()
    {
        const string payload = """{"message":"Say \"}\" and [then]", "path":"C:\\data\\", "nested":[1]}""";
        Assert.Equal(payload, LlmJsonExtractor.TryExtractObject($"Result: {payload} followed by }}."));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    [InlineData("No result")]
    [InlineData("{\"x\":[1,2}")]
    [InlineData("{\"x\":\"unfinished}")]
    [InlineData("```json\n[0,1,]\n```")]
    [InlineData("{\"x\":,\"nested\":{\"valid\":true}}")]
    public void InvalidPayloadReturnsNull(string? raw)
    {
        Assert.Null(LlmJsonExtractor.TryExtractObject(raw));
        Assert.Null(LlmJsonExtractor.TryExtractArray(raw));
    }

    [Fact]
    public void AValueInsideTheWrongRootIsNotAStandalonePayload()
    {
        Assert.Null(LlmJsonExtractor.TryExtractArray("{\"ranking\":[1,0]}"));
        Assert.Null(LlmJsonExtractor.TryExtractObject("[{\"query\":\"test\"}]"));
    }
    [Fact]
    public void RecoversObjectAfterUnclosedPrefix() => Assert.Equal("{\"ok\":true}", LlmJsonExtractor.TryExtractObject("{\"broken\":1\n{\"ok\":true}"));

    [Fact]
    public void RecoversArrayAfterUnclosedPrefix() => Assert.Equal("[3,4]", LlmJsonExtractor.TryExtractArray("[1,2\n[3,4]"));

    [Fact]
    public void BalancedInvalidRootDoesNotExposeNestedValue() => Assert.Null(LlmJsonExtractor.TryExtractObject("{\"x\":{\"valid\":true},}"));

    [Fact]
    public void BalancedInvalidRootAllowsLaterIndependentValue() => Assert.Equal("{\"ok\":true}", LlmJsonExtractor.TryExtractObject("{\"x\":{\"valid\":true},} {\"ok\":true}"));

    [Fact]
    public void UnterminatedStringDoesNotRecoverAmbiguousValue() => Assert.Null(LlmJsonExtractor.TryExtractObject("{\"x\":\"unfinished\n{\"ok\":true}"));

    [Fact]
    public void NoWhitespaceBoundaryDoesNotRecover() => Assert.Null(LlmJsonExtractor.TryExtractObject("{\"x\":1{\"ok\":true}"));
    [Fact]
    public void RecoversAfterQuotedEscapedDelimiters() => Assert.Equal("{\"ok\":true}", LlmJsonExtractor.TryExtractObject("{\"x\":\"escaped \\\" { ignored\", \"y\":1\n{\"ok\":true}"));

    [Fact]
    public void RecoversInsideFence() => Assert.Equal("{\"ok\":true}", LlmJsonExtractor.TryExtractObject("```json\n{\"x\":1\n{\"ok\":true}\n```"));

    [Fact]
    public void DepthOverflowFailsClosed() => Assert.Null(LlmJsonExtractor.TryExtractArray(new string('[', 65) + new string(']', 65) + " [1]"));

    [Fact]
    public void ScanBudgetFailsClosed() => Assert.Null(LlmJsonExtractor.TryExtractArray(string.Concat(Enumerable.Repeat("[ ", 32)) + "[1]"));

    [Theory]
    [InlineData(32, true)]
    [InlineData(33, false)]
    public void RecoveryAttemptLimitIsBounded(int count, bool expected)
    {
        var raw = string.Concat(Enumerable.Repeat("[ [ } ", count)) + "{\"ok\":true}";
        Assert.Equal(expected ? "{\"ok\":true}" : null, LlmJsonExtractor.TryExtractObject(raw));
    }
    [Fact]
    public void UnclosedOuterCanRecoverNestedObject() => Assert.Equal("{\"ok\":true}", LlmJsonExtractor.TryExtractObject("{\"outer\": {\"ok\":true}"));

}
