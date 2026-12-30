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

        var styleFonts = BuildStyleFontResolver(doc.MainDocumentPart);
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
                var text = ExtractParagraphText(p, styleFonts).Trim();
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
                var mdTable = FormatWordTable(table, styleFonts);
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

    private static string FormatWordTable(Table table, DocxFontResolver styleFonts)
    {
        var rows = table.Elements<TableRow>().ToList();
        if (rows.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        for (var r = 0; r < rows.Count; r++)
        {
            var cells = rows[r].Elements<TableCell>()
                .Select(c => ExtractCellText(c, styleFonts).Replace('\n', ' ').Replace('|', '/').Trim())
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

    private static string ExtractCellText(TableCell cell, DocxFontResolver styleFonts)
    {
        var paragraphs = cell.Elements<Paragraph>().ToList();
        if (paragraphs.Count == 0) return cell.InnerText;
        return string.Join(" ", paragraphs.Select(p => ExtractParagraphText(p, styleFonts).Trim()).Where(t => t.Length > 0));
    }

    private static string ExtractParagraphText(Paragraph p, DocxFontResolver styleFonts)
    {
        var paraStyleId = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        var paraDefaultFont = styleFonts.ResolveFontForStyle(paraStyleId);
        var sb = new StringBuilder();

        void AppendRun(Run run)
        {
            var runFontName = ExtractRunFontName(run.RunProperties?.RunFonts)
                ?? styleFonts.ResolveFontForStyle(run.RunProperties?.RunStyle?.Val?.Value)
                ?? paraDefaultFont;
            var legacyFont = LegacyVietnameseEncoding.DetectFont(runFontName);

            foreach (var child in run.ChildElements)
            {
                switch (child)
                {
                    case Text text:
                        sb.Append(legacyFont == LegacyVietnameseFont.None
                            ? text.Text
                            : LegacyVietnameseEncoding.ConvertToUnicode(text.Text, legacyFont));
                        break;
                    case TabChar:
                        sb.Append('\t');
                        break;
                    case Break:
                        sb.Append('\n');
                        break;
                }
            }
        }

        foreach (var child in p.ChildElements)
        {
            switch (child)
            {
                case Run run:
                    AppendRun(run);
                    break;
                case Hyperlink link:
                    foreach (var run in link.Elements<Run>())
                        AppendRun(run);
                    break;
                case SdtRun sdt when sdt.SdtContentRun is not null:
                    foreach (var run in sdt.SdtContentRun.Elements<Run>())
                        AppendRun(run);
                    break;
            }
        }

        return sb.ToString();
    }

    private static string? ExtractRunFontName(RunFonts? fonts)
        => fonts?.Ascii?.Value ?? fonts?.HighAnsi?.Value ?? fonts?.ComplexScript?.Value;

    private static DocxFontResolver BuildStyleFontResolver(MainDocumentPart? mainPart)
    {
        var styles = mainPart?.StyleDefinitionsPart?.Styles;
        var defaultFont = ExtractRunFontName(styles?.DocDefaults?.RunPropertiesDefault?.RunPropertiesBaseStyle?.RunFonts);
        var styleMap = new Dictionary<string, (string? Font, string? BasedOn)>(StringComparer.OrdinalIgnoreCase);

        if (styles is not null)
        {
            foreach (var style in styles.Elements<Style>())
            {
                var id = style.StyleId?.Value;
                if (string.IsNullOrWhiteSpace(id)) continue;
                var font = ExtractRunFontName(style.StyleRunProperties?.RunFonts);
                var basedOn = style.BasedOn?.Val?.Value;
                styleMap[id] = (font, basedOn);
            }
        }

        return new DocxFontResolver(defaultFont, styleMap);
    }

    private sealed class DocxFontResolver(
        string? defaultFont,
        Dictionary<string, (string? Font, string? BasedOn)> styleMap)
    {
        public string? ResolveFontForStyle(string? styleId)
        {
            var visited = 0;
            var current = styleId;
            while (!string.IsNullOrWhiteSpace(current) && visited < 16 && styleMap.TryGetValue(current, out var entry))
            {
                if (!string.IsNullOrWhiteSpace(entry.Font))
                    return entry.Font;
                current = entry.BasedOn;
                visited++;
            }
            return defaultFont;
        }
    }
}
