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
}
