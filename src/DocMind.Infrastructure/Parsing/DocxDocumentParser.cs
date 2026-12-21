using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Options;
using DocMind.Domain.Entities;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Parsing;

public sealed class DocxDocumentParser(IOptions<IngestionOptions>? options = null) : IDocumentParser
{
    private const string DocxMime = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    public bool CanParse(string fileName, string contentType)
        => Path.GetExtension(fileName).Equals(".docx", StringComparison.OrdinalIgnoreCase)
           || contentType.Equals(DocxMime, StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(
        Stream content,
        string fileName,
        CancellationToken ct = default)
    {
        using var package = await OpenXmlPackageGuard.OpenAsync(content, options?.Value ?? new IngestionOptions(), ct);
        using var doc = WordprocessingDocument.Open(package.Stream, isEditable: false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is null) return [];

        var segments = new List<ParsedSegment>();
        var currentTitle = Path.GetFileNameWithoutExtension(fileName);
        var currentText = new StringBuilder();
        var headings = new List<(int Level, DocumentBranch Branch)>();
        var elementIndex = 0;

        foreach (var element in body.Elements())
        {
            ct.ThrowIfCancellationRequested();
            elementIndex++;

            if (element is Paragraph p)
            {
                var text = p.InnerText.Trim();
                if (string.IsNullOrWhiteSpace(text)) continue;

                var styleId = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
                var isHeading = styleId is not null &&
                    styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase);

                if (isHeading)
                {
                    Flush();
                    var level = int.TryParse(styleId.AsSpan("Heading".Length), out var parsedLevel) ? parsedLevel : 1;
                    headings.RemoveAll(heading => heading.Level >= level);
                    var kind = headings.Count == 0 ? DocumentNodeType.Chapter : DocumentNodeType.Section;
                    headings.Add((level, new DocumentBranch($"heading-{elementIndex}", kind, text)));
                    currentTitle = text;
                    currentText.AppendLine($"## {text}");
                }
                else
                {
                    currentText.AppendLine(text);
                }
            }
            else if (element is Table table)
            {
                var mdTable = FormatWordTable(table);
                if (!string.IsNullOrWhiteSpace(mdTable))
                {
                    Flush();
                    var tableTitle = $"Table {elementIndex}";
                    var path = headings.Select(heading => heading.Branch)
                        .Append(new DocumentBranch($"table-{elementIndex}", DocumentNodeType.Table, tableTitle)).ToArray();
                    segments.Add(new ParsedSegment(mdTable, null, currentTitle, TreePath: path));
                }
            }
        }

        Flush();
        return segments;

        void Flush()
        {
            if (currentText.Length == 0) return;
            var path = headings.Select(heading => heading.Branch)
                .Append(new DocumentBranch($"paragraph-{segments.Count}", DocumentNodeType.Paragraph, currentTitle)).ToArray();
            segments.Add(new ParsedSegment(currentText.ToString().Trim(), null, currentTitle, TreePath: path));
            currentText.Clear();
        }
    }

    private static string FormatWordTable(Table table)
    {
        var rows = table.Elements<TableRow>().ToList();
        if (rows.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        for (var r = 0; r < rows.Count; r++)
        {
            var cells = rows[r].Elements<TableCell>()
                .Select(c => c.InnerText.Replace('\n', ' ').Replace('|', '/').Trim())
                .ToList();
            if (cells.Count == 0) continue;

            sb.AppendLine($"| {string.Join(" | ", cells)} |");
            if (r == 0)
            {
                sb.AppendLine($"| {string.Join(" | ", cells.Select(_ => "---"))} |");
            }
        }

        return sb.ToString().Trim();
    }
}
