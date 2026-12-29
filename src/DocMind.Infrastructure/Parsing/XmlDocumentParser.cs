using System.Xml;
using System.Xml.Linq;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Parsing;

public sealed class XmlDocumentParser(IOptions<IngestionOptions>? options = null) : IDocumentParser
{
    private const int MaxElementDepth = 128;
    private const int MaxXmlElements = 20_000;

    public bool CanParse(string fileName, string contentType)
        => Path.GetExtension(fileName).Equals(".xml", StringComparison.OrdinalIgnoreCase)
           || contentType.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
           || contentType.Equals("text/xml", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var reader = XmlReader.Create(content, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = (options?.Value ?? new IngestionOptions()).MaxFileSizeBytes
        });
        var root = (await XDocument.LoadAsync(reader, LoadOptions.None, ct)).Root;
        if (root is null) return [];

        var segments = new List<ParsedSegment>();
        var visited = 0;
        Visit(root, "/" + NodeTest(root.Name), [], segments, ref visited, ct);
        return segments;
    }

    private static void Visit(XElement element, string path, IReadOnlyList<DocumentBranch> ancestors, List<ParsedSegment> segments, ref int visited, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (++visited > MaxXmlElements)
            throw new InvalidDataException($"XML element count exceeds {MaxXmlElements}.");
        if (ancestors.Count >= MaxElementDepth)
            throw new InvalidDataException($"XML element depth exceeds {MaxElementDepth}.");

        var sourceMeta = new DocumentSourceMeta(Xpath: path);
        DocumentBranch[] branches = [.. ancestors, new DocumentBranch(path, DocumentNodeType.XmlElement, element.Name.LocalName, sourceMeta)];
        var fields = element.Attributes().Where(a => !a.IsNamespaceDeclaration)
            .Select(a => $"@{NodeTest(a.Name)}: {a.Value}").ToList();
        var text = string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value));
        if (!string.IsNullOrWhiteSpace(text)) fields.Add(text);
        if (fields.Count > 0)
        {
            segments.Add(new ParsedSegment(
                string.Join('\n', fields), null, element.Name.LocalName,
                SourceMeta: sourceMeta, TreePath: branches));
        }

        var totals = element.Elements().CountBy(child => child.Name).ToDictionary();
        var positions = new Dictionary<XName, int>();
        foreach (var child in element.Elements())
        {
            var position = positions.GetValueOrDefault(child.Name) + 1;
            positions[child.Name] = position;
            var suffix = totals[child.Name] > 1 ? $"[{position}]" : string.Empty;
            Visit(child, path + "/" + NodeTest(child.Name) + suffix, branches, segments, ref visited, ct);
        }
    }

    private static string NodeTest(XName name)
        => name.Namespace == XNamespace.None
            ? name.LocalName
            : $"*[local-name()='{name.LocalName}' and namespace-uri()={XPathLiteral(name.NamespaceName)}]";

    private static string XPathLiteral(string value)
    {
        if (!value.Contains('\'')) return $"'{value}'";
        if (!value.Contains('"')) return $"\"{value}\"";
        return "concat(" + string.Join(", \"'\", ", value.Split('\'').Select(part => $"'{part}'")) + ")";
    }
}
