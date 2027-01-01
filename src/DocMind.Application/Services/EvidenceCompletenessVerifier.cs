using System.Globalization;
using System.Text.RegularExpressions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

/// <summary>
/// Deterministically verifies per-source required facts before answer generation and
/// checks claim-to-citation grounding (including direct numeric contradictions) after generation (V4 N2).
/// </summary>
public static partial class EvidenceCompletenessVerifier
{
    public static EvidenceAssessment? Assess(
        string query,
        IReadOnlyList<RetrievalResult> hits,
        IReadOnlyList<KnowledgeDocument>? scopedDocs = null,
        IReadOnlyList<TruncatedSourceNotice>? truncatedSources = null,
        string? tableCalculation = null)
    {
        if (string.IsNullOrWhiteSpace(query) || hits.Count == 0)
            return null;

        var requestedPage = ExtractRequestedPage(query);
        var truncatedByDoc = (truncatedSources ?? [])
            .GroupBy(t => t.DocumentId)
            .ToDictionary(g => g.Key, g => g.First());

        var requestedFacts = DetectRequestedFactTypes(query);
        var hasPageBeyondTruncatedWindow = requestedPage is int pCheck
            && hits.Any(h => truncatedByDoc.TryGetValue(h.DocumentId, out var t)
                && pCheck > t.IndexedPageCount
                && pCheck <= t.OriginalPageCount);

        if (requestedFacts.Count == 0)
        {
            if (!hasPageBeyondTruncatedWindow)
                return null;
            requestedFacts.Add("page_coverage");
        }

        var versions = (scopedDocs ?? [])
            .GroupBy(d => d.Id)
            .ToDictionary(g => g.Key, g => g.First().Version);
        var isComparisonQuery = IsComparisonQuery(query);
        var explicitCodes = ExtractExplicitQueryCodes(query);

        var docGroups = hits.GroupBy(h => h.DocumentId).ToArray();
        // When an explicit SKU/contract code is requested and at least one document in a broad scope
        // (e.g. FullContext) matches it, skip unrelated documents that do not reference that code.
        if (explicitCodes.Length > 0 && docGroups.Length > 1)
        {
            var matchingGroups = docGroups
                .Where(g => g.Any(h => ContainsAnyCode(h.Content, explicitCodes)))
                .ToArray();
            if (matchingGroups.Length > 0)
                docGroups = matchingGroups;
        }

        var findings = new List<EvidenceFactFinding>();
        var missingFacts = new List<string>();
        var conflictingFacts = new List<string>();
        var effectivePricesByDoc = new List<(Guid DocId, string FileName, decimal NormalizedValue, string RawLabel, EvidenceLocation Location)>();

        foreach (var group in docGroups)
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

            // When the user explicitly asks about a specific page within the indexed window,
            // only chunks from that page can satisfy page-scoped facts.
            var pageScopedHits = !outsideIndexedWindow && requestedPage is int targetPage
                ? docHits.Where(h => (h.PageNumber ?? h.SourceMeta?.Page) == targetPage).ToArray()
                : docHits;

            // When explicit SKU/contract codes are present, restrict hits to those mentioning at least one code.
            var scopedHits = explicitCodes.Length > 0
                ? pageScopedHits.Where(h => ContainsAnyCode(h.Content, explicitCodes)).ToArray()
                : pageScopedHits;

            foreach (var factType in requestedFacts)
            {
                if (outsideIndexedWindow)
                {
                    findings.Add(new EvidenceFactFinding(
                        factType,
                        fileName,
                        EvidenceFactStatus.OutsideIndexedPages,
                        $"Requested page {requestedPage} is outside indexed pages 1-{truncation!.IndexedPageCount}/{truncation.OriginalPageCount}.",
                        []));
                    continue;
                }

                if (factType == "page_coverage")
                    continue;

                if (factType == "price")
                {
                    var verifiedHit = FindVerifiedPrice(scopedHits, explicitCodes);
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
                    else if (scopedHits.Any(h => h.NeedsReview || OcrAmountReview.Required(h.Content)))
                    {
                        var flagged = scopedHits.First(h => h.NeedsReview || OcrAmountReview.Required(h.Content));
                        findings.Add(new EvidenceFactFinding(
                            "price",
                            fileName,
                            EvidenceFactStatus.Uncertain,
                            "Only superseded or needs-review amounts found; excluded from effective price calculation.",
                            [ToLocation(flagged, version)]));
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

                if (factType == "fx_date"
                    && !string.IsNullOrWhiteSpace(tableCalculation)
                    && FxDateEvidenceRegex().IsMatch(tableCalculation))
                {
                    findings.Add(new EvidenceFactFinding(
                        factType,
                        fileName,
                        EvidenceFactStatus.Verified,
                        "Exchange rate effective date verified via structured FX calculation.",
                        [ToLocation(docHits[0], version)]));
                    continue;
                }

                var matched = FindFactEvidence(factType, scopedHits);
                if (matched is not null)
                {
                    findings.Add(new EvidenceFactFinding(
                        factType,
                        fileName,
                        EvidenceFactStatus.Verified,
                        $"{factType} verified in {fileName}.",
                        [ToLocation(matched, version)]));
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
            return new ClaimGroundingSummary(0, 0, null, false, 0, 0);

        var maxCitation = citations.Count;
        var segments = SplitClaimSentences(answer);
        if (segments.Count == 0)
            return new ClaimGroundingSummary(0, 0, null, false, 0, 0);

        var cited = 0;
        var grounded = 0;
        var contradicted = 0;
        foreach (var claim in segments)
        {
            var validIndices = CitationMarkerRegex().Matches(claim)
                .Cast<Match>()
                .Select(m => int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) ? idx : -1)
                .Where(idx => idx >= 1 && idx <= maxCitation)
                .Distinct()
                .ToArray();

            if (validIndices.Length == 0)
                continue;

            cited++;
            var citedExcerpts = validIndices
                .Select(idx => citations[idx - 1].Snippet ?? string.Empty)
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .ToArray();

            if (HasDirectNumericContradiction(claim, citedExcerpts))
            {
                contradicted++;
                continue;
            }

            grounded++;
        }

        return new ClaimGroundingSummary(
            TotalClaims: segments.Count,
            GroundedClaims: grounded,
            GroundedRatio: Math.Round((double)grounded / segments.Count, 4),
            Gradable: true,
            CitedClaims: cited,
            ContradictedClaims: contradicted);
    }

    private static bool HasDirectNumericContradiction(string claim, string[] citedExcerpts)
    {
        if (citedExcerpts.Length == 0) return false;
        var combinedSource = string.Join('\n', citedExcerpts);

        // 1) Percentage contradiction check (e.g., claim says "18%" while cited source only states "8%").
        var claimPercents = ExtractPercentages(claim);
        if (claimPercents.Count > 0)
        {
            var sourcePercents = ExtractPercentages(combinedSource);
            if (sourcePercents.Count > 0 && claimPercents.Any(p => !sourcePercents.Contains(p)))
                return true;
        }

        // 2) Same-currency unit-amount contradiction check (skipped for derived totals, post-VAT, or FX conversions).
        if (!DerivedCalculationCueRegex().IsMatch(claim))
        {
            var claimAmounts = ExtractCurrencyValues(claim);
            if (claimAmounts.Count > 0)
            {
                var sourceAmounts = ExtractCurrencyValues(combinedSource);
                foreach (var (currency, value) in claimAmounts)
                {
                    var sameCurrencySource = sourceAmounts
                        .Where(s => string.Equals(s.Currency, currency, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (sameCurrencySource.Length > 0 && sameCurrencySource.All(s => s.Value != value))
                        return true;
                }
            }
        }

        return false;
    }

    private static HashSet<decimal> ExtractPercentages(string text)
    {
        var values = new HashSet<decimal>();
        foreach (Match m in PercentageRegex().Matches(text))
        {
            var raw = m.Groups[1].Value.Replace(',', '.');
            if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var val))
                values.Add(val);
        }
        return values;
    }

    private static List<(string Currency, decimal Value)> ExtractCurrencyValues(string text)
    {
        var list = new List<(string Currency, decimal Value)>();
        foreach (Match match in CurrencyAmountRegex().Matches(text))
        {
            if (TryExtractCurrencyMatch(match, out var amount, out var currency, out _))
                list.Add((currency, amount));
        }
        return list;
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

    internal static string[] ExtractExplicitQueryCodes(string query)
    {
        var matches = ExplicitCodeRegex().Matches(query);
        if (matches.Count == 0) return [];
        return matches.Cast<Match>()
            .Select(m => m.Value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool ContainsAnyCode(string content, string[] codes)
    {
        foreach (var code in codes)
        {
            if (ContainsCodeWithBoundary(content, code))
                return true;
        }
        return false;
    }

    private static bool ContainsCodeWithBoundary(string content, string code)
    {
        for (var idx = 0; idx < content.Length;)
        {
            var found = content.IndexOf(code, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return false;
            var beforeOk = found == 0 || !char.IsLetterOrDigit(content[found - 1]);
            var end = found + code.Length;
            var afterOk = end >= content.Length || !char.IsLetterOrDigit(content[end]);
            if (beforeOk && afterOk) return true;
            idx = found + 1;
        }
        return false;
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

    private static (RetrievalResult Hit, decimal Amount, string RawLabel)? FindVerifiedPrice(
        RetrievalResult[] hits, string[] explicitCodes)
    {
        foreach (var hit in hits)
        {
            if (hit.NeedsReview) continue;
            var effectiveText = OcrAmountReview.Mask(hit.Content, forCalculation: true);

            // When a chunk contains multiple SKU rows, prefer prices on lines/rows matching a queried code.
            if (explicitCodes.Length > 0)
            {
                var matchingLines = effectiveText
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => ContainsAnyCode(line, explicitCodes))
                    .ToArray();
                foreach (var line in matchingLines)
                {
                    if (TryFindPriceInText(line, out var lineAmt, out var lineLabel))
                        return (hit, lineAmt, lineLabel);
                }
            }

            if (TryFindPriceInText(effectiveText, out var amount, out var rawLabel))
                return (hit, amount, rawLabel);
        }
        return null;
    }

    private static bool TryFindPriceInText(string text, out decimal amount, out string rawLabel)
    {
        foreach (Match match in CurrencyAmountRegex().Matches(text))
        {
            if (TryExtractCurrencyMatch(match, out amount, out _, out rawLabel))
                return true;
        }
        foreach (Match match in SplitTableCurrencyRegex().Matches(text))
        {
            var numericPart = match.Groups[1].Value;
            var currency = NormalizeCurrencySymbol(match.Groups[2].Value);
            if (TryParseNormalizedAmount(numericPart, out amount) && amount > 0)
            {
                rawLabel = $"{numericPart} {currency}";
                return true;
            }
        }
        amount = 0;
        rawLabel = string.Empty;
        return false;
    }

    private static bool TryExtractCurrencyMatch(Match match, out decimal amount, out string currency, out string rawLabel)
    {
        if (match.Groups[1].Success)
        {
            var numericPart = match.Groups[1].Value;
            currency = NormalizeCurrencySymbol(match.Groups[2].Value);
            if (TryParseNormalizedAmount(numericPart, out amount) && amount > 0)
            {
                rawLabel = match.Value.Trim();
                return true;
            }
        }
        else if (match.Groups[4].Success)
        {
            var numericPart = match.Groups[4].Value;
            currency = NormalizeCurrencySymbol(match.Groups[3].Value);
            if (TryParseNormalizedAmount(numericPart, out amount) && amount > 0)
            {
                rawLabel = match.Value.Trim();
                return true;
            }
        }
        amount = 0;
        currency = string.Empty;
        rawLabel = string.Empty;
        return false;
    }

    private static string NormalizeCurrencySymbol(string raw) => raw.Trim().ToUpperInvariant() switch
    {
        "$" => "USD",
        "€" => "EUR",
        "£" => "GBP",
        "¥" => "JPY",
        "₩" => "KRW",
        "Đ" or "₫" or "VNĐ" => "VND",
        var other => other
    };

    private static bool TryParseNormalizedAmount(string raw, out decimal value)
    {
        var cleaned = raw.Replace(" ", "", StringComparison.Ordinal).Replace("\u00A0", "", StringComparison.Ordinal);
        if (cleaned.Contains('.') && cleaned.Contains(','))
        {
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
        "vat" => hits.FirstOrDefault(h => HasPositiveVatEvidence(h.Content)),
        "unit" => hits.FirstOrDefault(h => UnitEvidenceRegex().IsMatch(string.Join(' ', AccentInsensitiveText.Terms(h.Content)))),
        "quantity" => hits.FirstOrDefault(h => QuantityEvidenceRegex().IsMatch(string.Join(' ', AccentInsensitiveText.Terms(h.Content)))),
        "fx_date" => hits.FirstOrDefault(h => FxDateEvidenceRegex().IsMatch(h.Content)),
        "warranty" => hits.FirstOrDefault(h => WarrantyEvidenceRegex().IsMatch(string.Join(' ', AccentInsensitiveText.Terms(h.Content)))),
        _ => null
    };

    private static bool HasPositiveVatEvidence(string content)
    {
        foreach (var rawLine in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!VatEvidenceRegex().IsMatch(rawLine))
                continue;
            if (NegatedVatRegex().IsMatch(rawLine))
                continue;
            if (PositiveVatValueRegex().IsMatch(rawLine))
                return true;
        }
        return false;
    }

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

    [GeneratedRegex(@"(?<!\b(?:tac|tham|quoc|chuyen|danh|hoang)\s+)\b(?:gia(?!\s+(?:dinh|nhap|han)\b)|price|prices|cost|don gia|bao gia|thanh tien|effective price|unit price)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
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

    [GeneratedRegex(@"\b(?!(?:19|20)\d{2}-\d{2}-\d{2}\b)[A-Za-z]{2,12}-[A-Za-z0-9][A-Za-z0-9-]{0,20}\b", RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitCodeRegex();

    // Group 1+2: suffix currency (e.g. "12500 KRW", "15.000.000 VND", "1,450.00 CHF").
    // Group 3+4: prefix currency (e.g. "USD 12500", "$12,500.50"); grouped thousands uses '+' before ungrouped '\d+' with strict trailing boundary.
    [GeneratedRegex(@"(?<![\p{L}\d])(\d{1,3}(?:[., \u00a0]\d{3})+(?:[.,]\d{1,2})?|\d+(?:[.,]\d{1,2})?)\s*(VND|VNĐ|USD|EUR|CHF|AUD|CAD|JPY|GBP|KRW|đ|₫)(?![\p{L}\d])|(?<![\p{L}\d])(USD|EUR|CHF|AUD|CAD|JPY|GBP|KRW|\$|€|£|¥|₩)\s*(\d{1,3}(?:[., \u00a0]\d{3})+(?:[.,]\d{1,2})?|\d+(?:[.,]\d{1,2})?)(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyAmountRegex();

    [GeneratedRegex(@"(?<![\p{L}\d])(\d{1,3}(?:[., \u00a0]\d{3})+(?:[.,]\d{1,2})?|\d+(?:[.,]\d{1,2})?)(?!\d)\s*(?:\||</td>\s*<td[^>]*>)\s*(VND|VNĐ|USD|EUR|CHF|AUD|CAD|JPY|GBP|KRW|đ|₫)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SplitTableCurrencyRegex();

    [GeneratedRegex(@"(?<![\d.,])(\d{1,3}(?:[.,]\d{1,2})?)\s*%", RegexOptions.CultureInvariant)]
    private static partial Regex PercentageRegex();

    [GeneratedRegex(@"\b(?:tổng|total|sau\s+vat|sau\s+thu[eế]|đã\s+gồm\s+vat|quy\s+đổi|converted|chênh\s+lệch|difference|tăng\s+thêm|giảm)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DerivedCalculationCueRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9]-)\b(?:VAT|GTGT|thu[eế]\s*(?:GTGT|VAT|giá trị gia tăng)?)\b(?!-[A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VatEvidenceRegex();

    [GeneratedRegex(@"\b(?:not\s+yet\s+available|not\s+available|unavailable|no\s+(?:vat|tax)\s+(?:info|information|rate)|tbd|n/a|chưa\s+có|không\s+có\s+thông\s+tin|chưa\s+rõ|chưa\s+xác\s+định)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NegatedVatRegex();

    [GeneratedRegex(@"\d+(?:[.,]\d+)?\s*%|\b(?:chưa\s+(?:bao\s+)?gồm|đã\s+(?:bao\s+)?gồm|chua\s+(?:bao\s+)?gom|da\s+(?:bao\s+)?gom|exclusive|inclusive|excl\.?|incl\.?|exempt|miễn\s+(?:thu[eế]|vat)|mien\s+(?:thue|vat)|không\s+chịu\s+thu[eế])\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PositiveVatValueRegex();

    [GeneratedRegex(@"\b(?:don vi|unit|uom|bo|cai|chiec|thung|hop|pcs|set|each|kg|m2|kw|mw|trieu\s+dong|nghin\s+dong)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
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
