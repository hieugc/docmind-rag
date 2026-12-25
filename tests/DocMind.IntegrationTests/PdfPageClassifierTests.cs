using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;

namespace DocMind.IntegrationTests;

public sealed class PdfPageClassifierTests
{
    [Fact]
    public void CoverageClipsAndMergesRectanglesAndIgnoresInvalidCoordinates()
    {
        PdfRect[] rectangles = [new(-10, 0, 40, 100), new(20, 0, 60, 100),
            new(double.NaN, 0, 100, 100), new(90, 70, 90, 90), new(105, 1, 110, 5)];
        Assert.Equal(0.6, PdfPageClassifier.ComputeUnionCoverageRatio(100, 100, rectangles), precision: 6);
    }

    [Theory]
    [InlineData(0.19, "Scan", PdfPageRoute.HybridNativeAndFigures)]
    [InlineData(0.20, "Scan", PdfPageRoute.FullPageVisionOcr)]
    [InlineData(0.45, "Kết quả kiểm tra thiết bị và phiên bản dữ liệu của tài liệu hướng dẫn", PdfPageRoute.HybridNativeAndFigures)]
    [InlineData(0.45, "日本語の文書です。ここから本文が始まります。関連する資料も確認できます。処理後の文書には見出しがあります。", PdfPageRoute.HybridNativeAndFigures)]
    [InlineData(0.45, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz ~~~ ¬¬¬ ¦¦¦ ¤¤¤ ¯¯¯ ¸¸¸", PdfPageRoute.FullPageVisionOcr)]
    [InlineData(0.85, "A clean digital text layer above a large image may still be a scan.", PdfPageRoute.FullPageVisionOcr)]
    public void ScanPolicyIncludesBoundaryValues(double coverage, string text, PdfPageRoute expected)
        => Assert.Equal(expected, PdfPageClassifier.Classify(text, 100, 100,
            [new(0, 0, coverage * 100, 100)], 1).Route);

    [Fact]
    public void Classifier_RoutesFullPageScanWithNoisyEmbeddedText_ToFullPageVision()
    {
        // A covering image with a noisy embedded text layer.
        var rects = new[] { new PdfRect(0, 0, 612, 792) };
        var result = PdfPageClassifier.Classify(
            nativeText: "Fig. 1. a, CY ,Y (9 (9 ~o P4' q7 r4 event. We are assuming...",
            pageWidth: 612, pageHeight: 792,
            imageRects: rects, validFigureCount: 1);

        Assert.Equal(PdfPageRoute.FullPageVisionOcr, result.Route);
        Assert.True(result.ImageCoverageRatio >= 0.99);
    }

    [Fact]
    public void Classifier_DetectsStripedScannedPage_ViaUnionCoverage()
    {
        // Four adjacent strips cover the whole page.
        var strips = new[]
        {
            new PdfRect(0, 0, 600, 200),
            new PdfRect(0, 200, 600, 400),
            new PdfRect(0, 400, 600, 600),
            new PdfRect(0, 600, 600, 800)
        };

        var result = PdfPageClassifier.Classify(
            nativeText: "Some embedded text",
            pageWidth: 600, pageHeight: 800,
            imageRects: strips, validFigureCount: 4);

        Assert.Equal(PdfPageRoute.FullPageVisionOcr, result.Route);
        Assert.Equal(1.0, result.ImageCoverageRatio, precision: 3);
    }

    [Fact]
    public void Classifier_RoutesCleanDigitalPageWithSmallFigure_ToHybrid()
    {
        var smallFigure = new[] { new PdfRect(50, 300, 550, 500) }; // ~21% diện tích trang
        var cleanText = new string('a', 120) + " Distributed systems use logical clocks.";

        var result = PdfPageClassifier.Classify(
            nativeText: cleanText,
            pageWidth: 612, pageHeight: 792,
            imageRects: smallFigure, validFigureCount: 1);

        Assert.Equal(PdfPageRoute.HybridNativeAndFigures, result.Route);
    }

}
