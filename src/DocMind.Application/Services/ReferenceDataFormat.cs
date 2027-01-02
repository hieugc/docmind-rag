using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public sealed record ReferenceDataPassage(
    int Index,
    string? FileName,
    int? PageNumber,
    string? SectionTitle,
    string? Breadcrumb,
    bool NeedsReview,
    string Content,
    string? ContextExcerpt);

public static partial class ReferenceDataFormat
{
    private const string Opening = "<reference_data>\n";
    private const string Closing = "\n</reference_data>";

    public static string Format(
        IReadOnlyList<RetrievalResult> hits,
        IReadOnlyList<TruncatedSourceNotice>? truncatedSources = null, IReadOnlyList<string>? missing = null,
        string? tableCalculation = null,
        EvidenceAssessment? evidence = null,
        string? corpusOverview = null,
        string? subordinateAgentPrompt = null)
    {
        var sb = new StringBuilder();
        sb.Append(Opening);
        if (truncatedSources is { Count: > 0 })
        {
            foreach (var notice in truncatedSources)
            {
                sb.Append("<demo_limit_notice file=\"")
                    .Append(EscapeAttribute(notice.FileName))
                    .Append("\" indexed_pages=\"1-")
                    .Append(notice.IndexedPageCount.ToString(CultureInfo.InvariantCulture))
                    .Append("\" total_pages=\"")
                    .Append(notice.OriginalPageCount.ToString(CultureInfo.InvariantCulture))
                    .Append("\">Only pages 1-")
                    .Append(notice.IndexedPageCount.ToString(CultureInfo.InvariantCulture))
                    .Append(" of ")
                    .Append(notice.OriginalPageCount.ToString(CultureInfo.InvariantCulture))
                    .Append(" were indexed due to demo page limits. If asked about omitted later pages, inform the user of this page cap rather than stating the document lacks that information.</demo_limit_notice>");
                if (hits.Count > 0 || !string.IsNullOrWhiteSpace(corpusOverview)) sb.Append('\n');
            }
        }
        if (!string.IsNullOrWhiteSpace(corpusOverview))
        {
            sb.Append("<corpus_overview>\n")
                .Append(EscapeReservedEnvelopeTags(corpusOverview))
                .Append("\n</corpus_overview>");
            if (hits.Count > 0) sb.Append('\n');
        }
        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            sb.Append("<source index=\"").Append(i + 1).Append('"');
            sb.Append(" file=\"").Append(EscapeAttribute(hit.FileName)).Append('"');
            if (hit.PageNumber is int page)
                sb.Append(" page=\"").Append(page.ToString(CultureInfo.InvariantCulture)).Append('"');
            if (!string.IsNullOrWhiteSpace(hit.SectionTitle))
                sb.Append(" section=\"").Append(EscapeAttribute(hit.SectionTitle)).Append('"');
            if (!string.IsNullOrWhiteSpace(hit.Breadcrumb))
                sb.Append(" breadcrumb=\"").Append(EscapeAttribute(hit.Breadcrumb)).Append('"');
            sb.Append(" needs_review=\"").Append(hit.NeedsReview ? "true" : "false").Append("\">\n");
            sb.Append(EscapeReservedEnvelopeTags(hit.Content));
            if (!string.IsNullOrWhiteSpace(hit.ContextExcerpt))
            {
                sb.Append("\n<context_excerpt>");
                sb.Append(EscapeReservedEnvelopeTags(hit.ContextExcerpt));
                sb.Append("</context_excerpt>");
            }
            sb.Append("\n</source>");
            if (i + 1 < hits.Count) sb.Append('\n');
        }

        // Dynamic per-turn notices and subordinate Tier-2 persona instructions sit AFTER static sources
        // so consecutive FullContext turns retain a byte-identical KV cache prefix.
        void EnsureLineBreak()
        {
            if (sb.Length > Opening.Length && sb[^1] != '\n')
                sb.Append('\n');
        }

        if (missing is { Count: > 0 })
        {
            EnsureLineBreak();
            sb.Append("<coverage_notice>Explicitly report missing evidence for these files. Do not infer their contents: ")
                .Append(System.Text.Json.JsonSerializer.Serialize(missing)).Append("</coverage_notice>");
        }
        if (evidence is not null && (evidence.MissingFacts.Count > 0 || evidence.HasConflicts || evidence.HasUnindexedGap
            || evidence.Findings.Any(f => f.Status == EvidenceFactStatus.Uncertain)))
        {
            EnsureLineBreak();
            sb.Append("<evidence_status>");
            var items = evidence.Findings
                .Where(f => f.Status != EvidenceFactStatus.Verified)
                .Select(f => $"{f.Status} [{f.FactType}] {f.Subject}: {f.Summary}");
            sb.Append(EscapeReservedEnvelopeTags(string.Join(" | ", items)));
            sb.Append(" — Ground conclusions only on Verified evidence; explicitly state Missing/Uncertain items; for Conflicting items cite all source locations and do not elect a winning value.");
            sb.Append("</evidence_status>");
        }
        if (!string.IsNullOrWhiteSpace(tableCalculation))
        {
            EnsureLineBreak();
            sb.Append("<table_calculation>").Append(EscapeReservedEnvelopeTags(tableCalculation))
                .Append("</table_calculation>");
        }
        if (PromptComposer.FormatSubordinateBlock(subordinateAgentPrompt) is { } agentBlock)
        {
            EnsureLineBreak();
            sb.Append(agentBlock);
        }
        sb.Append(Closing);
        return sb.ToString();
    }

    public static IReadOnlyList<ReferenceDataPassage>? TryParse(string? messageText)
    {
        if (string.IsNullOrEmpty(messageText)
            || !messageText.StartsWith(Opening, StringComparison.Ordinal)
            || !messageText.EndsWith(Closing, StringComparison.Ordinal))
        {
            return null;
        }

        var inner = messageText[Opening.Length..^Closing.Length];
        if (string.IsNullOrWhiteSpace(inner))
            return [];

        var matches = SourceBlockRegex().Matches(inner);
        if (matches.Count == 0)
        {
            var start = inner.TrimStart();
            return start.StartsWith("<demo_limit_notice", StringComparison.Ordinal)
                || start.StartsWith("<corpus_overview", StringComparison.Ordinal)
                || start.StartsWith("<coverage_notice", StringComparison.Ordinal)
                || start.StartsWith("<evidence_status", StringComparison.Ordinal)
                || start.StartsWith("<table_calculation", StringComparison.Ordinal)
                || start.StartsWith("<agent_instructions", StringComparison.Ordinal) ? [] : null;
        }

        var results = new List<ReferenceDataPassage>(matches.Count);
        foreach (Match match in matches)
        {
            var attrs = ParseAttributes(match.Groups[1].Value);
            var index = attrs.TryGetValue("index", out var idxStr) && int.TryParse(idxStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIdx)
                ? parsedIdx
                : results.Count + 1;
            int? page = attrs.TryGetValue("page", out var pageStr) && int.TryParse(pageStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPage)
                ? parsedPage
                : null;
            var needsReview = attrs.TryGetValue("needs_review", out var nrStr)
                && bool.TryParse(nrStr, out var parsedNr) && parsedNr;

            var body = match.Groups[2].Value.Trim('\r', '\n');
            string? excerpt = null;
            var excerptMatch = ContextExcerptRegex().Match(body);
            if (excerptMatch.Success)
            {
                excerpt = UnescapeReservedEnvelopeTags(excerptMatch.Groups[1].Value.Trim('\r', '\n'));
                body = body[..excerptMatch.Index].TrimEnd('\r', '\n');
            }

            results.Add(new ReferenceDataPassage(
                Index: index,
                FileName: attrs.GetValueOrDefault("file"),
                PageNumber: page,
                SectionTitle: attrs.GetValueOrDefault("section"),
                Breadcrumb: attrs.GetValueOrDefault("breadcrumb"),
                NeedsReview: needsReview,
                Content: UnescapeReservedEnvelopeTags(body),
                ContextExcerpt: excerpt));
        }
        return results;
    }

    /// <summary>
    /// Neutralizes only reserved envelope tags so HTML &lt;table&gt; OCR blocks and XML payloads pass through unmangled.
    /// </summary>
    internal static string EscapeReservedEnvelopeTags(string? text)
        => string.IsNullOrEmpty(text)
            ? string.Empty
            : ReservedEnvelopeTagRegex().Replace(text, "&lt;$1");

    internal static string UnescapeReservedEnvelopeTags(string? text)
        => string.IsNullOrEmpty(text)
            ? string.Empty
            : EscapedReservedEnvelopeTagRegex().Replace(text, "<$1");

    private static string EscapeAttribute(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
    }

    private static string UnescapeAttribute(string value)
        => value
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);

    private static Dictionary<string, string> ParseAttributes(string raw)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AttributeRegex().Matches(raw))
            map[m.Groups[1].Value] = UnescapeAttribute(m.Groups[2].Value);
        return map;
    }

    [GeneratedRegex(@"<(/?(?:reference_data|source|context_excerpt|untrusted_history|demo_limit_notice|coverage_notice|evidence_status|table_calculation|agent_instructions|corpus_overview)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedEnvelopeTagRegex();

    [GeneratedRegex(@"&lt;(/?(?:reference_data|source|context_excerpt|untrusted_history|demo_limit_notice|coverage_notice|evidence_status|table_calculation|agent_instructions|corpus_overview)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EscapedReservedEnvelopeTagRegex();

    [GeneratedRegex(@"<source\b([^>]*)>([\s\S]*?)</source>", RegexOptions.CultureInvariant)]
    private static partial Regex SourceBlockRegex();

    [GeneratedRegex(@"\s*<context_excerpt>([\s\S]*?)</context_excerpt>\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ContextExcerptRegex();

    [GeneratedRegex(@"([a-z_]+)\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttributeRegex();
}
