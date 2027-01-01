using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class AdaptiveStructureChunkerTests
{
    [Fact]
    public void Quotation_BindsSeparateOcrFootnoteRegionToSamePageTable_PreservingBboxAndPage()
    {
        var tableMeta = new DocumentSourceMeta(Page: 1, Bbox: [40, 200, 560, 620], RegionType: "table", FigureIndex: 1);
        var noteMeta = new DocumentSourceMeta(Page: 1, Bbox: [40, 60, 560, 120], RegionType: "table_footnote");
        var segments = new ParsedSegment[]
        {
            new("<table><tr><th>SKU</th><th>Don gia</th></tr><tr><td>WIND-01</td><td>120.000.000</td></tr></table>",
                PageNumber: 1, SectionTitle: "Bao gia", IsOcr: true, SourceMeta: tableMeta),
            new("Ghi chu VAT: Tat ca don gia chua bao gom VAT 8%; rieng ma WIND-02 mien VAT.",
                PageNumber: 1, SectionTitle: "Footnote", IsOcr: true, SourceMeta: noteMeta)
        };

        var (strategy, prepared) = AdaptiveStructureChunker.Prepare("bao_gia_wind.pdf", segments, 800);

        Assert.Equal(DocumentStructureKind.Quotation, strategy);
        Assert.Contains("VAT 8%", prepared[0].Text, StringComparison.Ordinal);
        Assert.Contains("WIND-02 mien VAT", prepared[0].Text, StringComparison.Ordinal);
        Assert.Equal(1, prepared[0].PageNumber);
        Assert.Equal(tableMeta.Bbox, prepared[0].SourceMeta?.Bbox);
        Assert.Equal("Quotation", prepared[0].SourceMeta?.ChunkingStrategy);
        Assert.Equal(AdaptiveStructureChunker.StrategyVersion, prepared[0].SourceMeta?.ChunkingStrategyVersion);
    }

    [Fact]
    public void FinancialReport_TracksScaleChangesAcrossPagesWithoutMixingMillionsAndThousands()
    {
        var segments = new ParsedSegment[]
        {
            new("Bao cao tai chinh Nam 2026\nDon vi tinh: trieu dong", PageNumber: 1, SectionTitle: "Page 1"),
            new("| Chi tieu | 2026 |\n| --- | --- |\n| Doanh thu | 450 |", PageNumber: 1, SectionTitle: "Bang can doi"),
            new("Thuyet minh chi tiet\nDon vi tinh: nghin dong", PageNumber: 2, SectionTitle: "Page 2"),
            new("| Khoan muc | 2026 |\n| --- | --- |\n| Chi phi quan ly | 12.500 |", PageNumber: 2, SectionTitle: "Thuyet minh")
        };

        var (strategy, prepared) = AdaptiveStructureChunker.Prepare("bctc_2026.pdf", segments, 800);

        Assert.Equal(DocumentStructureKind.FinancialReport, strategy);
        Assert.Contains("trieu dong", prepared[1].Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nghin dong", prepared[1].Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("nghin dong", prepared[3].Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("trieu dong", prepared[3].Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void V4Review_Quotation_MultiTableSamePage_DoesNotCrossBindTaxNotesBetweenTables()
    {
        var (_, parts) = AdaptiveStructureChunker.Prepare("quotation.pdf", [
            new ParsedSegment("| SKU | Price |\n| --- | --- |\n| SKU-A | 10 |", 1, "Table A",
                SourceMeta: new DocumentSourceMeta(Page: 1, RegionType: "table")),
            new("Note for SKU-A: VAT 8%", 1, "Note A"),
            new("| SKU | Price |\n| --- | --- |\n| SKU-B | 12 |", 1, "Table B",
                SourceMeta: new DocumentSourceMeta(Page: 1, RegionType: "table")),
            new("Note for SKU-B: VAT 10%", 1, "Note B")
        ], 800);

        Assert.Contains("VAT 8%", parts[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("VAT 10%", parts[0].Text, StringComparison.Ordinal);
        Assert.Contains("VAT 10%", parts[2].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("VAT 8%", parts[2].Text, StringComparison.Ordinal);
    }
}
