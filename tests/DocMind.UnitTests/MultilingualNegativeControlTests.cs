using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

/// <summary>
/// Mandatory multilingual negative controls required by docs/RAG-CONVENTIONS.md §3
/// plus atomic verification checks for Phase 3.
/// </summary>
public sealed class MultilingualNegativeControlTests
{
    [Theory]
    [InlineData("Nhóm tác giả sử dụng kiến trúc nào trong bài báo?")]
    [InlineData("Quy trình gia công cơ khí chính xác gồm những bước nào?")]
    [InlineData("Giá trị cốt lõi của công ty được nêu ở mục nào?")]
    [InlineData("Chính sách bảo mật dữ liệu áp dụng cho gia đình nhân viên không?")]
    public void Group1_HomonymsAndFalsePositiveSubstrings_NeverTriggerPriceChecks(string query)
    {
        var hit = new RetrievalResult(
            Guid.NewGuid(), Guid.NewGuid(), "handbook.pdf", 0,
            "Công ty áp dụng quy trình tiêu chuẩn ISO và nêu rõ giá trị cốt lõi ở mục 2.",
            null, 1, 0.9, 0.8, 0.85);

        var assessment = EvidenceCompletenessVerifier.Assess(query, [hit]);
        Assert.Null(assessment);
    }

    [Theory]
    [InlineData("Xin chào bạn, báo giá mã AVN-102 là bao nhiêu?")]
    [InlineData("Hello there, summarize the warranty terms in policy.pdf")]
    [InlineData("Tóm tắt các file và tính tổng cột Profit")]
    public void Group2_CompoundGreetingAndOverviewQueries_NeverShortCircuitAsPureGreetingOrInventory(string query)
    {
        Assert.False(RagChatService.IsStandaloneGreeting(query));
        var sources = new[]
        {
            new ScopedSource(Guid.NewGuid(), "policy.pdf"),
            new ScopedSource(Guid.NewGuid(), "sales.xlsx")
        };
        var intent = NotebookOverviewPolicy.ClassifyOverview(query, sources);
        Assert.NotEqual(NotebookIntent.Inventory, intent);
    }

    [Theory]
    [InlineData("Tra cứu thông số mã 70120 trong bảng", "70120")]
    [InlineData("Compare SKU12345 specifications across docs", "SKU12345")]
    [InlineData("Thông số bộ chuyển đổi A200 và PUMP-X500", "A200")]
    public void Group3_HyphenlessAndHyphenatedCodes_ExtractedWithoutLanguageBlocklist(string query, string expectedCode)
    {
        var codes = EvidenceCompletenessVerifier.ExtractExplicitQueryCodes(query);
        Assert.Contains(expectedCode, codes, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Group4_ArithmeticSafeNumericCheck_EvaluatesAgainstFullContentAndRejectsUnverifiedDerivedClaims()
    {
        var docId = Guid.NewGuid();
        var chunkId = Guid.NewGuid();
        // Snippet is truncated before the price, while full RetrievalResult.Content has the exact value.
        var fullHit = new RetrievalResult(
            chunkId, docId, "quote.pdf", 0,
            "Header text that takes up the first 250 characters... Final confirmed amount is 68,500,000 VND with VAT 8%.",
            null, 1, 0.9, 0.8, 0.85);
        var citations = new[]
        {
            new Citation(1, chunkId, docId, "quote.pdf", 1, null, "Header text that takes up the first 250 characters...", 0.9)
        };

        // 1) Verified algebraic VAT calculation (68,500,000 * 1.08 = 73,980,000) is accepted against full Content.
        var validDerived = EvidenceCompletenessVerifier.VerifyAnswerClaims(
            "Giá sau thuế là 73,980,000 VND (68,500,000 × 1.08) [1].",
            citations,
            [fullHit]);
        Assert.Equal(0, validDerived.ContradictedClaims);
        Assert.Equal(1, validDerived.GroundedClaims);

        // 2) Fabricated number with "tổng" / "-" cue MUST NOT be blindly exempted by DerivedCalculationCueRegex.
        var fabricated = EvidenceCompletenessVerifier.VerifyAnswerClaims(
            "Tổng giá sau VAT - giảm trừ là 99,000,000 VND [1].",
            citations,
            [fullHit]);
        Assert.Equal(1, fabricated.ContradictedClaims);
        Assert.Equal(0, fabricated.GroundedClaims);
    }

    [Fact]
    public void Group5_UnitScaledTables_NeverMislabeledAsBillionOrTyFromRawMagnitude()
    {
        var doc = new KnowledgeDocument
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            NotebookId = Guid.NewGuid(),
            FileName = "financials.xlsx",
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ContentHash = "h1"
        };
        var nodeId = Guid.NewGuid();
        var sheetName = "Bao cao doanh thu (triệu đồng)";
        doc.Chunks.Add(new DocumentChunk
        {
            DocumentId = doc.Id,
            NodeId = nodeId,
            ChunkIndex = 0,
            Content = "| Hang muc | Doanh thu (triệu đồng) |\n| --- | --- |\n| Q1 | 600000000 |\n| Q2 | 600000000 |",
            SourceMetaJson = DocumentSourceMeta.Serialize(new DocumentSourceMeta(Sheet: sheetName, RowStart: 2, RowEnd: 3))
        });

        var parsed = new ParsedSheet(sheetName,
        [
            new(1, ["Hang muc", "Doanh thu (triệu đồng)"]),
            new(2, ["Q1", "600000000"]),
            new(3, ["Q2", "600000000"])
        ]);

        var sheets = SpreadsheetProfiles.Create(doc, [parsed]);
        var sheet = Assert.Single(sheets);
        Assert.Equal(1_000_000m, sheet.UnitScale);
        Assert.Equal("VND", sheet.Currency);
    }
}
