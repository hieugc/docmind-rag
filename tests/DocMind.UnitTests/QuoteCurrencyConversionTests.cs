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

    [Theory]
    [InlineData("Tổng giá quy đổi sang VND theo tỷ giá ngày 2026-12-29", "VND", "2026-12-29")]
    [InlineData("Tổng tiền tính bằng VND ngày 2026-12-29", "VND", "2026-12-29")]
    [InlineData("Total cost converted to VND as of 2026-12-29", "VND", "2026-12-29")]
    [InlineData("SUM(Price) in KRW as of 2027-02-01", "KRW", "2027-02-01")]
    public void ParseInstruction_AcceptsNaturalVietnameseAndEnglishFxPhrasing(string query, string expectedCurrency, string expectedDate)
    {
        var parsed = QuoteCurrencyConversion.ParseInstruction(query);
        Assert.NotNull(parsed);
        Assert.Null(parsed.Error);
        Assert.Equal(expectedCurrency, parsed.Currency);
        Assert.Equal(DateOnly.ParseExact(expectedDate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), parsed.AsOf);
    }

    [Theory]
    [InlineData("KRW", "KRW")]
    [InlineData("krw", "KRW")]
    [InlineData("₩", "KRW")]
    public void NormalizeCurrency_SupportsKrwAndWonSymbol(string raw, string expected)
    {
        Assert.Equal(expected, QuoteCurrencyConversion.NormalizeCurrency(raw));
    }
}
