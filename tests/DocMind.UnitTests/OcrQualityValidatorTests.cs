using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.UnitTests;

public sealed class OcrQualityValidatorTests
{
    [Theory]
    [InlineData("SUPERSEDED ~~1.950.000.000 VND~~ — Giá hiệu lực 1.620.000.000 VND")]
    [InlineData("Giá mới 1.620.000.000 VND, giá đã hủy bỏ 1.950.000.000 VND")]
    public void SupersededAmount_MixedLineOnlyMasksCancelledNumber(string text)
    {
        var segment = OcrPageProcessor.ToSegment(new OcrResult(text, 0.98), new OcrPageImageData([1], "image/png"), 1)!;
        Assert.DoesNotContain("1.950", segment.Text);
        Assert.Contains("1.620", segment.Text);
        Assert.True(segment.NeedsReview);
    }

    [Theory]
    [InlineData("~~1.950.000.000 VND~~")]
    [InlineData("Tổng giá 1,950,000,000 VND\nSUPERSEDED")]
    [InlineData("1.950.000.000 đ\nĐÃ HỦY BỎ")]
    [InlineData("<del>1.950.000.000</del>")]
    [InlineData("Giá cũ bị gạch bỏ 1.950.000.000 VND")]
    public void SupersededAmount_RequiresReviewWithoutLosingActivePrice(string old)
    {
        var markdown = old + "\nGiá hiệu lực 1.620.000.000 VND";
        var check = OcrQualityValidator.Validate(markdown, "figure", 0.95, 0.75);
        Assert.True(check.IsValid);
        Assert.True(check.ForceNeedsReview);
        Assert.Equal(0.95, check.AdjustedConfidence);
        var segment = OcrPageProcessor.ToSegment(new OcrResult(markdown, 0.95),
            new OcrPageImageData([1], "image/png", new DocumentSourceMeta(Page: 1, RegionType: "figure")), 1)!;
        Assert.True(segment.NeedsReview);
        Assert.DoesNotContain("950", segment.Text);
        Assert.Contains("cần xác minh", segment.Text);
        Assert.Contains("1.620.000.000 VND", segment.Text);
    }

    [Theory]
    [InlineData("SUPERSEDED — 02/01/2027")]
    [InlineData("~~bản cũ~~\nGiá hiệu lực 1.620.000.000 VND")]
    [InlineData("Đơn giá chưa bao gồm VAT 8% là 68.500.000 VND")]
    [InlineData("OMB No. 1545-0003")]
    public void UnrelatedNumbers_DoNotTriggerAmountVerification(string text)
    {
        var check = OcrQualityValidator.Validate(text, "plain_text", 0.96, 0.75);
        Assert.False(check.ForceNeedsReview);
    }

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

    [Fact]
    public void Validate_AllowsForm1040HtmlTableWithRepeatedCheckboxAndBlankRows()
    {
        var form1040 = """
            <table>
              <tr><th>Line</th><th>Description</th><th>Amount</th></tr>
              <tr><td>1a</td><td>Total amount from Form(s) W-2, box 1</td><td>$</td></tr>
              <tr><td>1b</td><td>Household employee wages not reported on Form(s) W-2</td><td>$</td></tr>
              <tr><td>1c</td><td>Tip income not reported on line 1a</td><td>$</td></tr>
              <tr><td>1d</td><td>Medicaid waiver payments</td><td>$</td></tr>
              <tr>
                <td>[ ] Single</td>
                <td>[ ] Married filing jointly</td>
                <td>[ ] Head of household</td>
              </tr>
              <tr>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
              </tr>
              <tr>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
              </tr>
              <tr>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
              </tr>
              <tr>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
                <td>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;</td>
              </tr>
              <tr><td>2a</td><td>Tax-exempt interest</td><td>$</td></tr>
              <tr><td>2b</td><td>Taxable interest</td><td>$</td></tr>
            </table>
            """;

        var result = OcrQualityValidator.Validate(form1040, "table", 0.94, 0.75);
        Assert.True(result.IsValid, $"Expected Form 1040 table to be valid, got failure '{result.FailureReason}'.");
    }

    [Fact]
    public void Validate_FullPageFormWithBlankHtmlTableRowsAndSignatureLines_DoesNotFalseFlagRepetitionLoop()
    {
        var form2848Page2 = """
            Form 2848 (Rev. 1-2021)　　　　　　　　　　　　　　Page **2**

            **7　Taxpayer declaration and signature.**

            ______________________________　　　　　________________
            Signature　　　　　　　　　　　　　　　Date
            ______________________________　　　　　________________
            Print name　　　　　　　　　　　　　　Title
            ______________________________　　　　　________________
            Witness signature　　　　　　　　　　Date
            ______________________________　　　　　________________
            Co-signer signature　　　　　　　　　Date

            <table>
            <tr><th>Designation</th><th>Licensing jurisdiction</th><th>Bar number</th><th>Signature</th><th>Date</th></tr>
            <tr><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td></tr>
            <tr><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td></tr>
            <tr><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td></tr>
            <tr><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td></tr>
            </table>
            """;

        var validResult = OcrQualityValidator.Validate(form2848Page2, "full_page", 0.95, 0.75);
        Assert.True(validResult.IsValid, $"Expected full_page Form 2848 page 2 to be valid, got '{validResult.FailureReason}'.");
        Assert.False(validResult.ForceNeedsReview);

        // Real semantic table repetition inside full_page must still be flagged.
        var loopedTable = """
            # Invoice Summary
            <table>
            <tr><th>Item</th><th>Description</th><th>Amount</th></tr>
            <tr><td>SKU-01</td><td>Repeated line item description error</td><td>100,000 VND</td></tr>
            <tr><td>SKU-01</td><td>Repeated line item description error</td><td>100,000 VND</td></tr>
            <tr><td>SKU-01</td><td>Repeated line item description error</td><td>100,000 VND</td></tr>
            <tr><td>SKU-01</td><td>Repeated line item description error</td><td>100,000 VND</td></tr>
            <tr><td>SKU-01</td><td>Repeated line item description error</td><td>100,000 VND</td></tr>
            </table>
            """;
        var tableLoop = OcrQualityValidator.Validate(loopedTable, "full_page", 0.95, 0.75);
        Assert.False(tableLoop.IsValid);
        Assert.Equal("RepetitionLoop", tableLoop.FailureReason);
        Assert.True(tableLoop.ForceNeedsReview);

        // Real prose repetition outside tables on full_page must still be flagged.
        var loopedProse = string.Join("\n",
            "Header paragraph with table below.",
            "<table><tr><th>A</th></tr><tr><td>1</td></tr></table>",
            "The taxpayer authorizes representative John Doe for federal tax matters.",
            "The taxpayer authorizes representative John Doe for federal tax matters.",
            "The taxpayer authorizes representative John Doe for federal tax matters.",
            "The taxpayer authorizes representative John Doe for federal tax matters.");
        var proseLoop = OcrQualityValidator.Validate(loopedProse, "full_page", 0.95, 0.75);
        Assert.False(proseLoop.IsValid);
        Assert.Equal("RepetitionLoop", proseLoop.FailureReason);
        Assert.True(proseLoop.ForceNeedsReview);
    }

    [Fact]
    public void BuildTaskGroupedBatches_CapsDenseTableBatchesAtTwo()
    {
        var tables = Enumerable.Range(0, 5)
            .Select(i => new OcrPageImageData([1, 2, 3, (byte)i], "image/png",
                new DocumentSourceMeta(Page: 1, RegionType: "table")))
            .ToArray();

        var batches = OcrPageProcessor.BuildTaskGroupedBatches(tables, maxCount: 6, maxBytes: 20 * 1024 * 1024);

        Assert.Equal([2, 2, 1], batches.Select(b => b.Count).ToArray());
    }

    [Fact]
    public void BuildMessages_VietnameseHistoryExceedingTokenBudget_DoesNotThrowIndexOutOfRange()
    {
        // Vietnamese text has high non-ASCII ratio so EstimateTokens exceeds chars/4;
        // previously remaining = MaxHistoryTokens - usedTokens became negative and crashed Truncate.
        var vietnameseTurn = string.Concat(Enumerable.Repeat("Nghị định hướng dẫn quản lý thuế và hóa đơn điện tử đối với hộ kinh doanh tại Việt Nam. ", 18));
        var history = Enumerable.Range(0, 6)
            .Select(i => new ChatTurn(i % 2 == 0 ? "user" : "assistant", vietnameseTurn))
            .ToArray();

        var messages = RagChatService.BuildMessages("System policy", "Tóm tắt tiếp điều kiện miễn thuế?", history, []);

        Assert.Equal(4, messages.Count);
        Assert.Equal("Tóm tắt tiếp điều kiện miễn thuế?", messages[3].Text);
    }

    [Theory]
    [InlineData("chat.answer")]
    [InlineData("ocr.vision.figure")]
    [InlineData("agent.planner")]
    public void BundledV2PromptDrafts_PassPromptTemplateValidateAndHash(string task)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocMind.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, "docs", "prompts", "v2", $"{task}.json");
        Assert.True(File.Exists(path), $"Missing bundled v2 prompt file at {path}.");

        var template = System.Text.Json.JsonSerializer.Deserialize<PromptTemplate>(
            File.ReadAllText(path),
            System.Text.Json.JsonSerializerOptions.Web);
        Assert.NotNull(template);
        var hash = template!.ValidateAndHash(task);
        Assert.Equal(64, hash.Length);
    }
}
