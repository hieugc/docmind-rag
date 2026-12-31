using System.Globalization;
using System.Text.RegularExpressions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

/// <summary>
/// Deterministically verifies per-source required facts before answer generation and
/// checks claim-to-citation grounding after generation (V4 N2).
/// </summary>
public static partial class EvidenceCompletenessVerifier
{
    public static EvidenceAssessment? Assess(
        string query,
        IReadOnlyList<RetrievalResult> hits,
        IReadOnlyList<KnowledgeDocument>? scopedDocs = null,
        IReadOnlyList<TruncatedSourceNotice>? truncatedSources = null)
    {
        if (string.IsNullOrWhiteSpace(query) || hits.Count == 0)
            return null;

        var requestedFacts = DetectRequestedFactTypes(query);
        if (requestedFacts.Count == 0)
            return null;

        var versions = (scopedDocs ?? [])
            .GroupBy(d => d.Id)
            .ToDictionary(g => g.Key, g => g.First().Version);
        var truncatedByDoc = (truncatedSources ?? [])
            .GroupBy(t => t.DocumentId)
            .ToDictionary(g => g.Key, g => g.First());
        var requestedPage = ExtractRequestedPage(query);
        var isComparisonQuery = IsComparisonQuery(query);

        var findings = new List<EvidenceFactFinding>();
        var missingFacts = new List<string>();
        var conflictingFacts = new List<string>();
        var effectivePricesByDoc = new List<(Guid DocId, string FileName, decimal NormalizedValue, string RawLabel, EvidenceLocation Location)>();

        foreach (var group in hits.GroupBy(h => h.DocumentId))
        {
            var docId = group.Key;
            var docHits = group.ToArray();
            var fileName = docHits[0].FileName;
            int? version = versions.TryGetValue(docId, out var v) ? v : null;
            truncatedByDoc.TryGetValue(docId, out var truncation);
            var outsideIndexedWindow = truncation is not null
                && requestedPage is int reqPage
                && reqPage > truncation.IndexedPageCount
                && reqPage <= truncation.OriginalPageCount;

            foreach (var factType in requestedFacts)
            {
                if (factType == "price")
                {
                    var verifiedHit = FindVerifiedPrice(docHits);
                    if (verifiedHit is { } found)
                    {
                        var loc = ToLocation(found.Hit, version);
                        findings.Add(new EvidenceFactFinding(
                            "price",
                            fileName,
                            EvidenceFactStatus.Verified,
                            $"Effective amount {found.RawLabel} verified.",
                            [loc]));
                        effectivePricesByDoc.Add((docId, fileName, found.Amount, found.RawLabel, loc));
                    }
                    else if (docHits.Any(h => h.NeedsReview || OcrAmountReview.Required(h.Content)))
                    {
                        var flagged = docHits.First(h => h.NeedsReview || OcrAmountReview.Required(h.Content));
                        findings.Add(new EvidenceFactFinding(
                            "price",
                            fileName,
                            EvidenceFactStatus.Uncertain,
                            "Only superseded or needs-review amounts found; excluded from effective price calculation.",
                            [ToLocation(flagged, version)]));
                    }
                    else if (outsideIndexedWindow)
                    {
                        findings.Add(new EvidenceFactFinding(
                            "price",
                            fileName,
                            EvidenceFactStatus.OutsideIndexedPages,
                            $"Requested page {requestedPage} is outside indexed pages 1-{truncation!.IndexedPageCount}/{truncation.OriginalPageCount}.",
                            []));
                    }
                    else
                    {
                        findings.Add(new EvidenceFactFinding(
                            "price",
                            fileName,
                            EvidenceFactStatus.Missing,
                            $"Effective price not found in retrieved evidence for {fileName}.",
                            []));
                        missingFacts.Add($"{fileName}: price");
                    }
                    continue;
                }

                var matched = FindFactEvidence(factType, docHits);
                if (matched is not null)
                {
                    findings.Add(new EvidenceFactFinding(
                        factType,
                        fileName,
                        EvidenceFactStatus.Verified,
                        $"{factType} verified in {fileName}.",
                        [ToLocation(matched, version)]));
                }
                else if (outsideIndexedWindow)
                {
                    findings.Add(new EvidenceFactFinding(
                        factType,
                        fileName,
                        EvidenceFactStatus.OutsideIndexedPages,
                        $"Requested page {requestedPage} is outside indexed pages 1-{truncation!.IndexedPageCount}/{truncation.OriginalPageCount}.",
                        []));
                }
                else
                {
                    findings.Add(new EvidenceFactFinding(
                        factType,
                        fileName,
                        EvidenceFactStatus.Missing,
                        $"{factType} not found in retrieved evidence for {fileName}.",
                        []));
                    missingFacts.Add($"{fileName}: {factType}");
                }
            }
        }

        // Cross-source conflict check for effective prices (e.g., Price List vs Addendum/Appendix).
        var distinctPriceSources = effectivePricesByDoc
            .GroupBy(p => p.DocId)
            .Select(g => g.First())
            .ToArray();
        if (distinctPriceSources.Length >= 2)
        {
            var distinctAmounts = distinctPriceSources.Select(p => p.NormalizedValue).Distinct().Count();
            var hasAddendum = distinctPriceSources.Any(p => IsAmendmentOrAddendumFile(p.FileName));
            if (distinctAmounts >= 2 && (hasAddendum || !isComparisonQuery))
            {
                var locations = distinctPriceSources.Select(p => p.Location).ToArray();
                var detail = string.Join(" vs ", distinctPriceSources.Select(p => $"{p.FileName} ({p.RawLabel})"));
                findings.Add(new EvidenceFactFinding(
                    "price",
                    "cross-source",
                    EvidenceFactStatus.Conflicting,
                    $"Conflicting effective prices across sources: {detail}. Cite all locations without selecting a winner.",
                    locations));
                conflictingFacts.Add($"price: {detail}");
            }
        }

        var requiredFindings = findings.Where(f => f.Status != EvidenceFactStatus.Conflicting).ToArray();
        var applicable = requiredFindings.Length;
        var verified = requiredFindings.Count(f => f.Status == EvidenceFactStatus.Verified);
        double? coverage = applicable == 0 ? null : Math.Round((double)verified / applicable, 4);
        var hasConflicts = conflictingFacts.Count > 0;
        var hasUnindexedGap = findings.Any(f => f.Status == EvidenceFactStatus.OutsideIndexedPages);

        return new EvidenceAssessment(
            Findings: findings,
            VerifiedRequiredCount: verified,
            ApplicableRequiredCount: applicable,
            EvidenceCoverage: coverage,
            HasConflicts: hasConflicts,
            HasUnindexedGap: hasUnindexedGap,
            MissingFacts: missingFacts,
            ConflictingFacts: conflictingFacts);
    }

    public static ClaimGroundingSummary VerifyAnswerClaims(string answer, IReadOnlyList<Citation> citations)
    {
        if (string.IsNullOrWhiteSpace(answer))
            return new ClaimGroundingSummary(0, 0, null, false);

        var maxCitation = citations.Count;
        var segments = SplitClaimSentences(answer);
        if (segments.Count == 0)
            return new ClaimGroundingSummary(0, 0, null, false);

        var grounded = 0;
        foreach (var claim in segments)
        {
            var matches = CitationMarkerRegex().Matches(claim);
            if (matches.Count > 0 && matches.Cast<Match>().Any(m =>
                int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)
                && idx >= 1 && idx <= maxCitation))
            {
                grounded++;
            }
        }

        return new ClaimGroundingSummary(
            TotalClaims: segments.Count,
            GroundedClaims: grounded,
            GroundedRatio: Math.Round((double)grounded / segments.Count, 4),
            Gradable: true);
    }

    private static List<string> DetectRequestedFactTypes(string query)
    {
        var folded = string.Join(' ', AccentInsensitiveText.Terms(query));
        var facts = new List<string>();
        if (PriceTermRegex().IsMatch(folded)) facts.Add("price");
        if (VatTermRegex().IsMatch(folded)) facts.Add("vat");
        if (UnitTermRegex().IsMatch(folded)) facts.Add("unit");
        if (QuantityTermRegex().IsMatch(folded)) facts.Add("quantity");
        if (FxDateTermRegex().IsMatch(folded)) facts.Add("fx_date");
        if (WarrantyTermRegex().IsMatch(folded)) facts.Add("warranty");
        return facts;
    }

    private static bool IsComparisonQuery(string query)
    {
        var folded = string.Join(' ', AccentInsensitiveText.Terms(query));
        return ComparisonRegex().IsMatch(folded);
    }

    private static bool IsAmendmentOrAddendumFile(string fileName)
    {
        var folded = string.Join(' ', AccentInsensitiveText.Terms(fileName));
        return folded.Contains("phu luc", StringComparison.Ordinal)
            || folded.Contains("dieu chinh", StringComparison.Ordinal)
            || folded.Contains("bo sung", StringComparison.Ordinal)
            || folded.Contains("addendum", StringComparison.Ordinal)
            || folded.Contains("appendix", StringComparison.Ordinal)
            || folded.Contains("amendment", StringComparison.Ordinal);
    }

    private static int? ExtractRequestedPage(string query)
    {
        var match = RequestedPageRegex().Match(query);
        if (!match.Success) return null;
        return int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var page)
            ? page
            : null;
    }

    private static (RetrievalResult Hit, decimal Amount, string RawLabel)? FindVerifiedPrice(RetrievalResult[] hits)
    {
        foreach (var hit in hits)
        {
            if (hit.NeedsReview) continue;
            var effectiveText = OcrAmountReview.Mask(hit.Content, forCalculation: true);
            foreach (Match match in CurrencyAmountRegex().Matches(effectiveText))
            {
                var numericPart = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                if (TryParseNormalizedAmount(numericPart, out var amount) && amount > 0)
                    return (hit, amount, match.Value.Trim());
            }
        }
        return null;
    }

    private static bool TryParseNormalizedAmount(string raw, out decimal value)
    {
        var cleaned = raw.Replace(" ", "", StringComparison.Ordinal).Replace("\u00A0", "", StringComparison.Ordinal);
        if (cleaned.Contains('.') && cleaned.Contains(','))
        {
            // Determine decimal separator by whichever occurs last.
            var lastDot = cleaned.LastIndexOf('.');
            var lastComma = cleaned.LastIndexOf(',');
            cleaned = lastComma > lastDot
                ? cleaned.Replace(".", "", StringComparison.Ordinal).Replace(',', '.')
                : cleaned.Replace(",", "", StringComparison.Ordinal);
        }
        else if (cleaned.Count(c => c == '.') > 1 || (cleaned.Contains('.') && cleaned.Split('.')[^1].Length == 3))
        {
            cleaned = cleaned.Replace(".", "", StringComparison.Ordinal);
        }
        else if (cleaned.Count(c => c == ',') > 1 || (cleaned.Contains(',') && cleaned.Split(',')[^1].Length == 3))
        {
            cleaned = cleaned.Replace(",", "", StringComparison.Ordinal);
        }
        else
        {
            cleaned = cleaned.Replace(',', '.');
        }
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }

    private static RetrievalResult? FindFactEvidence(string factType, RetrievalResult[] hits) => factType switch
    {
        "vat" => hits.FirstOrDefault(h => VatEvidenceRegex().IsMatch(h.Content)),
        "unit" => hits.FirstOrDefault(h => UnitEvidenceRegex().IsMatch(string.Join(' ', AccentInsensitiveText.Terms(h.Content)))),
        "quantity" => hits.FirstOrDefault(h => QuantityEvidenceRegex().IsMatch(string.Join(' ', AccentInsensitiveText.Terms(h.Content)))),
        "fx_date" => hits.FirstOrDefault(h => FxDateEvidenceRegex().IsMatch(h.Content)),
        "warranty" => hits.FirstOrDefault(h => WarrantyEvidenceRegex().IsMatch(string.Join(' ', AccentInsensitiveText.Terms(h.Content)))),
        _ => null
    };

    private static EvidenceLocation ToLocation(RetrievalResult hit, int? version)
        => new(
            DocumentId: hit.DocumentId,
            DocumentVersion: version,
            FileName: hit.FileName,
            ChunkId: hit.ChunkId,
            Page: hit.PageNumber ?? hit.SourceMeta?.Page,
            RegionType: hit.SourceMeta?.RegionType,
            Row: hit.SourceMeta?.RowStart,
            Sheet: hit.SourceMeta?.Sheet);

    private static List<string> SplitClaimSentences(string answer)
    {
        var claims = new List<string>();
        foreach (var rawLine in answer.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length < 12) continue;
            if (line.StartsWith('#') || line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith("```", StringComparison.Ordinal))
                continue;
            foreach (var part in SentenceSplitRegex().Split(line))
            {
                var trimmed = part.Trim();
                if (trimmed.Length >= 12)
                    claims.Add(trimmed);
            }
        }
        return claims;
    }

    [GeneratedRegex(@"\b(?:gia|price|prices|cost|don gia|bao gia|thanh tien|effective price|unit price)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PriceTermRegex();

    [GeneratedRegex(@"\b(?:vat|thue|tax|gtgt)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VatTermRegex();

    [GeneratedRegex(@"\b(?:don vi|unit|uom|quy cach)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitTermRegex();

    [GeneratedRegex(@"\b(?:so luong|quantity|qty)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuantityTermRegex();

    [GeneratedRegex(@"\b(?:ty gia|exchange rate|fx|quy doi|as of)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FxDateTermRegex();

    [GeneratedRegex(@"\b(?:bao hanh|warranty)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WarrantyTermRegex();

    [GeneratedRegex(@"\b(?:so sanh|compare|comparison|giua ba|giua cac|between|vendors|nha cung cap)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComparisonRegex();

    [GeneratedRegex(@"(?:trang|page|p\.)\s*(\d{1,5})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RequestedPageRegex();

    [GeneratedRegex(@"(?<![\p{L}\d])(\d{1,3}(?:[., \u00a0]\d{3})+|\d{4,16}(?:[.,]\d{1,2})?)\s*(?:VND|VNĐ|USD|EUR|CHF|AUD|CAD|JPY|GBP|đ|₫)\b|(?:USD|EUR|CHF|AUD|CAD|JPY|GBP|\$|€|£|¥)\s*(\d{1,3}(?:[., \u00a0]\d{3})*(?:[.,]\d{1,2})?|\d+(?:[.,]\d{1,2})?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyAmountRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9]-)\b(?:VAT|GTGT|thu[eế]\s*(?:GTGT|VAT|giá trị gia tăng)?)\b(?!-[A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VatEvidenceRegex();

    [GeneratedRegex(@"\b(?:don vi|unit|uom|bo|cai|chiec|thung|hop|pcs|set|each|kg|m2|kw|mw)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitEvidenceRegex();

    [GeneratedRegex(@"\b(?:so luong|quantity|qty|sl)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuantityEvidenceRegex();

    [GeneratedRegex(@"\b(?:20\d{2}-\d{2}-\d{2}|tỷ giá|exchange rate|FX)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FxDateEvidenceRegex();

    [GeneratedRegex(@"\b(?:bao hanh|warranty)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WarrantyEvidenceRegex();

    [GeneratedRegex(@"\[(\d{1,3})\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationMarkerRegex();

    [GeneratedRegex(@"(?<=[.!?。！？])\s+", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceSplitRegex();
}
