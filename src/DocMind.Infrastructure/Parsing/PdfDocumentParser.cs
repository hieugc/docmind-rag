using DocMind.Application.Abstractions;
using UglyToad.PdfPig;

namespace DocMind.Infrastructure.Parsing;

public sealed class PdfDocumentParser : IDocumentParser
{
    public bool CanParse(string fileName, string contentType)
    {
        return Path.GetExtension(fileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            || contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);
    }

    public Task<IReadOnlyList<ParsedSegment>> ParseAsync(
        Stream content,
        string fileName,
        CancellationToken ct = default)
    {
        var segments = new List<ParsedSegment>();
        using var pdf = PdfDocument.Open(content);

        foreach (var page in pdf.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            var text = page.Text;
            if (!string.IsNullOrWhiteSpace(text))
            {
                segments.Add(new ParsedSegment(text.Trim(), PageNumber: page.Number, SectionTitle: $"Page {page.Number}"));
            }
        }

        return Task.FromResult<IReadOnlyList<ParsedSegment>>(segments);
    }
}
