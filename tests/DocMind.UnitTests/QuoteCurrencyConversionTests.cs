using DocMind.Application.Services;

namespace DocMind.UnitTests;

public sealed class QuoteCurrencyConversionTests
{
    [Fact]
    public void ParseInstruction_ListingQuotesInCurrency_IsNotAnFxInstruction()
    {
        Assert.Null(QuoteCurrencyConversion.ParseInstruction("Liệt kê các báo giá in USD"));
    }

    [Theory]
    [InlineData("SUM(Price) in USD for SKU 001", "invalid_fx_syntax")]
    [InlineData("SUM(Price) in USD in VND", "invalid_fx_syntax")]
    [InlineData("SUM(Price) in VND as of 29-12-2026", "invalid_fx_date")]
    public void ParseInstruction_MalformedRequest_ReturnsSpecificError(string query, string code)
    {
        var actual = QuoteCurrencyConversion.ParseInstruction(query);
        Assert.NotNull(actual);
        Assert.StartsWith(code + ":", actual.Error, StringComparison.Ordinal);
        Assert.Null(actual.AsOf);
    }

    [Fact]
    public void ParseInstruction_TrailingQuestionMark_IsNotPartOfDate()
    {
        var parsed = QuoteCurrencyConversion.ParseInstruction("SUM(Price) in VND as of 2026-12-29?");
        Assert.NotNull(parsed);
        Assert.Equal("SUM(Price)", parsed.Query);
        Assert.Equal("VND", parsed.Currency);
        Assert.Equal(new DateOnly(2026, 12, 29), parsed.AsOf);
        Assert.Null(parsed.Error);
    }
}
