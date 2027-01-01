using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public enum DocumentStructureKind
{
    General,
    Quotation,
    Contract,
    FinancialReport
}

/// <summary>
/// Automatically classifies document structure (Quotation, Contract, FinancialReport, or General)
/// and binds structural context (VAT footnotes, chapter/article hierarchy, reporting period/scale)
/// before MarkdownAwareTextChunker splits segments while preserving original provenance metadata (V4 N4).
/// </summary>
public static partial class AdaptiveStructureChunker
{
    public const string StrategyVersion = "adaptive-v1";

    public static DocumentStructureKind Classify(string fileName, IReadOnlyList<ParsedSegment> segments)
    {
        if (segments.Count == 0)
            return DocumentStructureKind.General;

        var sample = fileName + "\n" + string.Join('\n', segments.Take(12).Select(s => s.Text.Length > 1200 ? s.Text[..1200] : s.Text));
        var folded = string.Join(' ', AccentInsensitiveText.Terms(sample));

        var contractScore = ScoreMatches(folded,
            ("hop dong", 3), ("agreement", 2), ("contract", 2),
            ("chuong", 2), ("dieu", 2), ("khoan", 2), ("article", 2), ("clause", 2),
            ("ben mua", 2), ("ben ban", 2), ("nghia vu", 1), ("phu luc", 1));

        var financialScore = ScoreMatches(folded,
            ("bao cao tai chinh", 4), ("bang can doi ke toan", 4), ("ket qua hoat dong kinh doanh", 4),
            ("luu chuyen tien te", 4), ("balance sheet", 4), ("income statement", 4), ("cash flow", 3),
            ("don vi tinh", 2), ("ky bao cao", 2), ("trieu dong", 2), ("nghin dong", 2),
            ("doanh thu thuan", 2), ("loi nhuan sau thue", 2), ("in millions", 2), ("in thousands", 2));

        var quotationScore = ScoreMatches(folded,
            ("bao gia", 4), ("bang gia", 4), ("quotation", 4), ("price list", 4),
            ("don gia", 2), ("unit price", 2), ("sku", 2), ("ma hang", 2),
            ("vat", 2), ("gtgt", 2), ("thanh tien", 2), ("bao hanh", 1));

        var maxScore = Math.Max(contractScore, Math.Max(financialScore, quotationScore));
        if (maxScore < 4)
            return DocumentStructureKind.General;

        if (financialScore >= contractScore && financialScore >= quotationScore)
            return DocumentStructureKind.FinancialReport;
        if (contractScore >= quotationScore)
            return DocumentStructureKind.Contract;
        return DocumentStructureKind.Quotation;
    }

    public static (DocumentStructureKind Strategy, IReadOnlyList<ParsedSegment> Segments) Prepare(
        string fileName,
        IReadOnlyList<ParsedSegment> segments,
        int maxChars)
    {
        if (segments.Count == 0)
            return (DocumentStructureKind.General, segments);

        var strategy = Classify(fileName, segments);
        var prepared = strategy switch
        {
            DocumentStructureKind.Quotation => PrepareQuotation(segments),
            DocumentStructureKind.Contract => PrepareContract(segments),
            DocumentStructureKind.FinancialReport => PrepareFinancialReport(segments),
            _ => segments
        };

        var tagged = new ParsedSegment[prepared.Count];
        for (var i = 0; i < prepared.Count; i++)
        {
            var seg = prepared[i];
            var meta = (seg.SourceMeta ?? new DocumentSourceMeta(Page: seg.PageNumber)) with
            {
                ChunkingStrategy = strategy.ToString(),
                ChunkingStrategyVersion = StrategyVersion
            };
            tagged[i] = seg with { SourceMeta = meta };
        }

        return (strategy, tagged);
    }

    public static DocumentNode StampRootNodeMeta(DocumentNode root, DocumentStructureKind strategy)
    {
        var existing = DocumentSourceMeta.Deserialize(root.SourceMetaJson) ?? new DocumentSourceMeta();
        var updated = existing with
        {
            ChunkingStrategy = strategy.ToString(),
            ChunkingStrategyVersion = StrategyVersion
        };
        return root with { SourceMetaJson = DocumentSourceMeta.Serialize(updated) };
    }

    private static IReadOnlyList<ParsedSegment> PrepareQuotation(IReadOnlyList<ParsedSegment> segments)
    {
        // Map table segment indices per page so multi-table pages bind tax/VAT footnotes only to their owning table.
        var tablesByPage = new Dictionary<int, List<int>>();
        var tableCodesByIndex = new Dictionary<int, HashSet<string>>();
        for (var i = 0; i < segments.Count; i++)
        {
            if (!IsTableSegment(segments[i])) continue;
            var page = segments[i].PageNumber ?? 0;
            if (!tablesByPage.TryGetValue(page, out var list)) tablesByPage[page] = list = [];
            list.Add(i);
            tableCodesByIndex[i] = EvidenceCompletenessVerifier.ExtractExplicitQueryCodes(segments[i].Text)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (tablesByPage.Count == 0)
            return segments;

        var notesByTableIndex = new Dictionary<int, List<string>>();
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (IsTableSegment(seg)) continue;
            var page = seg.PageNumber ?? 0;
            if (!tablesByPage.TryGetValue(page, out var pageTables) || pageTables.Count == 0)
                continue;

            var isFootnoteRegion = string.Equals(seg.SourceMeta?.RegionType, "table_footnote", StringComparison.OrdinalIgnoreCase);
            var precedingTable = pageTables.Where(tIdx => tIdx < i).LastOrDefault(-1);

            foreach (var rawLine in seg.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (rawLine.Length is < 10 or > 320) continue;
                if (!QuotationNoteLineRegex().IsMatch(rawLine)) continue;

                int? targetTable = null;
                if (pageTables.Count == 1)
                {
                    targetTable = pageTables[0];
                }
                else
                {
                    var noteCodes = EvidenceCompletenessVerifier.ExtractExplicitQueryCodes(rawLine);
                    if (noteCodes.Length > 0)
                    {
                        var matchingTables = pageTables
                            .Where(tIdx => noteCodes.Any(code => tableCodesByIndex[tIdx].Contains(code)))
                            .ToArray();
                        if (matchingTables.Length == 1)
                            targetTable = matchingTables[0];
                    }
                    else if (precedingTable >= 0 && (i == precedingTable + 1 || isFootnoteRegion))
                    {
                        targetTable = precedingTable;
                    }
                }

                if (targetTable is int dest)
                {
                    if (!notesByTableIndex.TryGetValue(dest, out var list)) notesByTableIndex[dest] = list = [];
                    if (!list.Contains(rawLine, StringComparer.OrdinalIgnoreCase))
                        list.Add(rawLine);
                }
            }
        }

        if (notesByTableIndex.Count == 0)
            return segments;

        var result = new List<ParsedSegment>(segments.Count);
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (notesByTableIndex.TryGetValue(i, out var notes))
            {
                var missingNotes = notes.Where(n => !seg.Text.Contains(n, StringComparison.OrdinalIgnoreCase)).Take(3).ToArray();
                if (missingNotes.Length > 0)
                {
                    var footer = "\n\n[Quote Context]\n" + string.Join('\n', missingNotes);
                    result.Add(seg with { Text = seg.Text.TrimEnd() + footer });
                    continue;
                }
            }
            result.Add(seg);
        }
        return result;
    }

    private static IReadOnlyList<ParsedSegment> PrepareContract(IReadOnlyList<ParsedSegment> segments)
    {
        string? activeChapter = null;
        string? activeArticle = null;
        var result = new List<ParsedSegment>(segments.Count);

        foreach (var seg in segments)
        {
            var text = seg.Text;
            var chapterMatch = ChapterRegex().Match(text);
            if (chapterMatch.Success)
                activeChapter = NormalizeHeadingLabel(chapterMatch.Groups[1].Value);

            var articleMatch = ArticleRegex().Match(text);
            if (articleMatch.Success)
                activeArticle = NormalizeHeadingLabel(articleMatch.Groups[1].Value);

            // When a single markdown segment contains both Chapter and Article headings, enrich Article headings
            // with their enclosing Chapter so heading-split chunks retain full Chapter > Article provenance.
            if (activeChapter is not null && text.Contains('#'))
            {
                var currentChapter = activeChapter;
                var lines = text.Split('\n');
                var modified = false;
                for (var i = 0; i < lines.Length; i++)
                {
                    var trimmed = lines[i].TrimStart();
                    if (!trimmed.StartsWith('#')) continue;
                    var ch = ChapterRegex().Match(lines[i]);
                    if (ch.Success)
                    {
                        currentChapter = NormalizeHeadingLabel(ch.Groups[1].Value);
                        continue;
                    }
                    var art = ArticleRegex().Match(lines[i]);
                    if (art.Success && !lines[i].Contains(currentChapter, StringComparison.OrdinalIgnoreCase))
                    {
                        var hashes = trimmed[..trimmed.TakeWhile(c => c == '#').Count()];
                        lines[i] = $"{hashes} {currentChapter} > {NormalizeHeadingLabel(art.Groups[1].Value)}";
                        modified = true;
                    }
                }
                if (modified)
                    text = string.Join('\n', lines);
            }

            var hierarchy = (activeChapter, activeArticle) switch
            {
                (not null, not null) => $"{activeChapter} > {activeArticle}",
                (null, not null) => activeArticle,
                (not null, null) => activeChapter,
                _ => seg.SectionTitle
            };

            if (!string.IsNullOrWhiteSpace(hierarchy) && !string.Equals(seg.SectionTitle, hierarchy, StringComparison.Ordinal))
            {
                var prefix = string.IsNullOrWhiteSpace(seg.SectionTitle)
                    || hierarchy.Contains(seg.SectionTitle, StringComparison.OrdinalIgnoreCase)
                    ? hierarchy
                    : $"{hierarchy} — {seg.SectionTitle}";
                result.Add(seg with { Text = text, SectionTitle = DocumentTreeBuilder.Truncate(prefix, 240) });
            }
            else if (!ReferenceEquals(text, seg.Text))
            {
                result.Add(seg with { Text = text });
            }
            else
            {
                result.Add(seg);
            }
        }

        return result;
    }

    private static IReadOnlyList<ParsedSegment> PrepareFinancialReport(IReadOnlyList<ParsedSegment> segments)
    {
        string? currentPeriod = null;
        string? currentScale = null;
        var result = new List<ParsedSegment>(segments.Count);

        foreach (var seg in segments)
        {
            // Track period and scale in document/page order so page 2 switching from triệu -> nghìn never mixes units.
            var periodMatch = FinancialPeriodRegex().Match(seg.Text);
            if (periodMatch.Success)
                currentPeriod = periodMatch.Value.Trim();

            var scaleMatch = FinancialScaleRegex().Match(seg.Text);
            if (scaleMatch.Success)
                currentScale = scaleMatch.Value.Trim();

            if (IsTableSegment(seg) && (currentPeriod is not null || currentScale is not null))
            {
                var banner = BuildFinancialBanner(currentPeriod, currentScale);
                var updatedText = InjectFinancialBannerIntoTables(seg.Text, currentPeriod, currentScale, banner);
                result.Add(updatedText == seg.Text ? seg : seg with { Text = updatedText });
                continue;
            }

            result.Add(seg);
        }

        return result;
    }

    private static string BuildFinancialBanner(string? period, string? scale)
    {
        var parts = new List<string>(2);
        if (period is not null) parts.Add(period);
        if (scale is not null) parts.Add(scale);
        return $"[Financial Context: {string.Join(" | ", parts)}]";
    }

    private static string InjectFinancialBannerIntoTables(string text, string? period, string? scale, string banner)
    {
        // If this segment has markdown headings separating a header section from a table section,
        // ensure each table's enclosing section carries the active period & scale context.
        var lines = text.Split('\n');
        var hasHeadings = lines.Any(l => l.TrimStart().StartsWith('#'));
        if (!hasHeadings)
        {
            var missingScale = scale is not null && !text.Contains(scale, StringComparison.OrdinalIgnoreCase);
            var missingPeriod = period is not null && !text.Contains(period, StringComparison.OrdinalIgnoreCase);
            return (missingScale || missingPeriod) ? $"{banner}\n\n{text}" : text;
        }

        var output = new List<string>(lines.Length + 4);
        var sectionText = new System.Text.StringBuilder();
        var sectionBannerInjected = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('#'))
            {
                sectionText.Clear();
                sectionBannerInjected = false;
                output.Add(line);
                continue;
            }
            var isTableStart = trimmed.StartsWith("<table", StringComparison.OrdinalIgnoreCase)
                || (i + 1 < lines.Length && line.Contains('|') && lines[i + 1].Contains('|')
                    && lines[i + 1].Trim().Trim('|').Split('|').All(c => c.Trim().All(ch => ch is '-' or ':')));
            if (isTableStart && !sectionBannerInjected)
            {
                var cur = sectionText.ToString();
                var missingScale = scale is not null && !cur.Contains(scale, StringComparison.OrdinalIgnoreCase);
                var missingPeriod = period is not null && !cur.Contains(period, StringComparison.OrdinalIgnoreCase);
                if (missingScale || missingPeriod)
                {
                    output.Add(banner);
                    output.Add(string.Empty);
                    sectionBannerInjected = true;
                }
            }
            sectionText.AppendLine(line);
            output.Add(line);
        }
        return string.Join('\n', output);
    }

    private static bool IsTableSegment(ParsedSegment seg)
        => seg.Table is not null
            || DocumentTreeContext.IsTableRegion(seg.SourceMeta)
            || DocumentTextPostProcessor.TryGetTableColumnCount(seg, out _)
            || seg.Text.Contains("\n| ---", StringComparison.Ordinal)
            || seg.Text.Contains("\n|---", StringComparison.Ordinal)
            || seg.Text.Contains("<table", StringComparison.OrdinalIgnoreCase);

    private static int ScoreMatches(string folded, params (string Term, int Weight)[] terms)
    {
        var score = 0;
        foreach (var (term, weight) in terms)
        {
            if (folded.Contains(term, StringComparison.Ordinal))
                score += weight;
        }
        return score;
    }

    private static string NormalizeHeadingLabel(string raw)
        => MultiSpaceRegex().Replace(raw.Trim().TrimStart('#').Trim(), " ");

    [GeneratedRegex(@"(?:ghi\s*ch[uú]|l[uư]u\s*[yý]|note|vat|gtgt|thu[eế]|hi[eệ]u\s*l[uự]c|validity|mi[eễ]n\s*vat|ch[uư]a\s*bao\s*g[oồ]m|[dđ][aã]\s*bao\s*g[oồ]m)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotationNoteLineRegex();

    [GeneratedRegex(@"(?:^|\n)\s*#{0,6}\s*((?:ch[uư][oơ]ng|chapter)\s+[IVXLCDM\d]+(?:\s*[:.\-–]\s*[^\n]{1,80})?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChapterRegex();

    [GeneratedRegex(@"(?:^|\n)\s*#{0,6}\s*((?:[dđ]i[eề]u|article|clause)\s+\d+(?:\.\d+)?(?:\s*[:.\-–]\s*[^\n]{1,80})?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArticleRegex();

    [GeneratedRegex(@"(?:k[yỳ]\s*b[aá]o\s*c[aá]o\s*[:\-]\s*[^\n]{2,50}|(?:n[aă]m|fy)\s*20\d{2}|q[1-4]\s*/\s*20\d{2})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FinancialPeriodRegex();

    [GeneratedRegex(@"(?:[dđ][oơ]n\s*v[iị]\s*(?:t[ií]nh)?\s*[:\-]\s*[^\n]{2,50}|in\s+(?:thousands|millions|billions)(?:\s+of\s+[A-Z]{3})?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FinancialScaleRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();
}
