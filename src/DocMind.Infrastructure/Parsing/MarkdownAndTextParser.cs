using System.Text;
using DocMind.Application.Abstractions;

namespace DocMind.Infrastructure.Parsing;

public sealed class MarkdownAndTextParser : IDocumentParser
{
    private static readonly string[] SupportedExtensions = [".md", ".markdown", ".txt"];

    public bool CanParse(string fileName, string contentType)
    {
        var ext = Path.GetExtension(fileName);
        return SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)
            || contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(
        Stream content,
        string fileName,
        CancellationToken ct = default)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var raw = await reader.ReadToEndAsync(ct);

        if (string.IsNullOrWhiteSpace(raw)) return [];

        var segments = new List<ParsedSegment>();
        var currentTitle = Path.GetFileNameWithoutExtension(fileName);
        var currentBody = new StringBuilder();

        foreach (var line in raw.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith('#'))
            {
                if (currentBody.Length > 0)
                {
                    segments.Add(new ParsedSegment(currentBody.ToString().Trim(), PageNumber: null, SectionTitle: currentTitle));
                    currentBody.Clear();
                }

                currentTitle = line.TrimStart('#', ' ').Trim();
                currentBody.AppendLine(line);
            }
            else
            {
                currentBody.AppendLine(line);
            }
        }

        if (currentBody.Length > 0)
        {
            segments.Add(new ParsedSegment(currentBody.ToString().Trim(), PageNumber: null, SectionTitle: currentTitle));
        }

        return segments;
    }
}
