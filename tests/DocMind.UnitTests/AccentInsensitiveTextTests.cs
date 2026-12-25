using DocMind.Application.Services;

namespace DocMind.UnitTests;

public sealed class AccentInsensitiveTextTests
{
    [Fact]
    public void ExtractQueryTerms_RemovesConservativeStopWordsAndPreservesNumbersAndVietnameseSyllables()
    {
        var vi = AccentInsensitiveText.ExtractQueryTerms(
            "Cho tôi biết thời hạn xử lý sự cố bảo mật là bao lâu?");
        Assert.Equal(["thoi", "han", "xu", "ly", "su", "co", "bao", "mat"], vi);

        var en = AccentInsensitiveText.ExtractQueryTerms(
            "What does error code ERR-409 mean?");
        Assert.Equal(["error", "code", "err", "409", "mean"], en);

        var onlyStopWords = AccentInsensitiveText.ExtractQueryTerms("What is it?");
        Assert.Equal(["what", "is", "it"], onlyStopWords);
    }
}
