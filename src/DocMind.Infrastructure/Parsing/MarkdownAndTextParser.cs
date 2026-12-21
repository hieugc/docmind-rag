using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;

namespace DocMind.Infrastructure.Parsing;

public sealed class MarkdownAndTextParser : IDocumentParser
{
    private static readonly string[] SupportedExtensions = [".md", ".markdown", ".txt"];

    public bool CanParse(string fileName, string contentType)
        => SupportedExtensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase)
            || contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var segments = new List<ParsedSegment>();
        var headings = new List<(int Level, DocumentBranch Branch)>();
        var current = new StringBuilder();
        var title = Path.GetFileNameWithoutExtension(fileName);
        char fence = '\0';
        var fenceLength = 0;
        var lineNumber = 0;

        while (await reader.ReadLineAsync(ct) is { } line)
        {
            lineNumber++;
            var trimmed = line.TrimStart();
            if (trimmed.Length >= 3 && trimmed[0] is '`' or '~')
            {
                var character = trimmed[0];
                var length = trimmed.TakeWhile(c => c == character).Count();
                if (length >= 3 && fence == '\0')
                {
                    fence = character;
                    fenceLength = length;
                }
                else if (character == fence && length >= fenceLength && string.IsNullOrWhiteSpace(trimmed[length..]))
                {
                    fence = '\0';
                }
                current.AppendLine(line);
                continue;
            }

            var level = trimmed.TakeWhile(c => c == '#').Count();
            if (fence == '\0' && level is > 0 and <= 6 && trimmed.Length > level && char.IsWhiteSpace(trimmed[level]))
            {
                Flush();
                title = trimmed[level..].Trim().TrimEnd('#').TrimEnd();
                headings.RemoveAll(heading => heading.Level >= level);
                var kind = headings.Count == 0 ? DocumentNodeType.Chapter : DocumentNodeType.Section;
                headings.Add((level, new DocumentBranch($"heading-{lineNumber}", kind, title)));
            }
            current.AppendLine(line);
        }

        Flush();
        return segments;

        void Flush()
        {
            var text = current.ToString().Trim();
            if (text.Length == 0) return;
            var path = headings.Select(heading => heading.Branch).ToList();
            path.Add(new DocumentBranch($"paragraph-{segments.Count}", DocumentNodeType.Paragraph, title));
            segments.Add(new ParsedSegment(text, null, title, TreePath: path));
            current.Clear();
        }
    }
}
