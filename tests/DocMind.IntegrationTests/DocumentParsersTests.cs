using System.Text;
using DocMind.Infrastructure.Parsing;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;

namespace DocMind.IntegrationTests;

public sealed class DocumentParsersTests
{
    [Fact]
    public async Task DocxParser_ExtractsHeadingsAndTables()
    {
        using var stream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document, true))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body(
                new Paragraph(
                    new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }),
                    new DocumentFormat.OpenXml.Wordprocessing.Run(new DocumentFormat.OpenXml.Wordprocessing.Text("Security Policy"))),
                new Paragraph(
                    new DocumentFormat.OpenXml.Wordprocessing.Run(new DocumentFormat.OpenXml.Wordprocessing.Text("All API keys must rotate every 90 days.")))));
            main.Document.Save();
        }

        stream.Position = 0;
        var parser = new DocxDocumentParser();
        var segments = await parser.ParseAsync(stream, "policy.docx");

        Assert.Single(segments);
        Assert.Equal("Security Policy", segments[0].SectionTitle);
        Assert.Contains("90 days", segments[0].Text);
    }

    [Fact]
    public async Task SpreadsheetParser_FormatsCsvAsMarkdownTableWithRepeatedHeaders()
    {
        var sb = new StringBuilder("Employee,Role,Location\n");
        for (var i = 1; i <= 25; i++)
        {
            sb.AppendLine($"User{i},Engineer,HCMC");
        }

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));
        var parser = new SpreadsheetDocumentParser();
        var segments = await parser.ParseAsync(stream, "team.csv");

        Assert.Equal(2, segments.Count);
        Assert.All(segments, s => Assert.Contains("| Employee | Role | Location |", s.Text));
        Assert.Contains("Rows 2-21", segments[0].SectionTitle);
        Assert.Contains("Rows 22-26", segments[1].SectionTitle);
    }

    [Fact]
    public async Task SpreadsheetParser_ExtractsXlsxSheets()
    {
        using var stream = new MemoryStream();
        using (var xl = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook, true))
        {
            var wbPart = xl.AddWorkbookPart();
            wbPart.Workbook = new Workbook();
            var wsPart = wbPart.AddNewPart<WorksheetPart>();
            wsPart.Worksheet = new Worksheet(new SheetData(
                new Row(
                    new Cell { CellReference = "A1", DataType = CellValues.String, CellValue = new CellValue("SKU") },
                    new Cell { CellReference = "B1", DataType = CellValues.String, CellValue = new CellValue("Price") }),
                new Row(
                    new Cell { CellReference = "A2", DataType = CellValues.String, CellValue = new CellValue("PRO-01") },
                    new Cell { CellReference = "B2", DataType = CellValues.Number, CellValue = new CellValue("199") })));

            var sheets = wbPart.Workbook.AppendChild(new Sheets());
            sheets.Append(new Sheet
            {
                Id = wbPart.GetIdOfPart(wsPart),
                SheetId = 1,
                Name = "Pricing"
            });
            wbPart.Workbook.Save();
        }

        stream.Position = 0;
        var parser = new SpreadsheetDocumentParser();
        var segments = await parser.ParseAsync(stream, "pricing.xlsx");

        Assert.Single(segments);
        Assert.Contains("Sheet: Pricing", segments[0].SectionTitle);
        Assert.Contains("| SKU | Price |", segments[0].Text);
        Assert.Contains("| PRO-01 | 199 |", segments[0].Text);
    }
}
