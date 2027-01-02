using DocMind.Domain.Models;

namespace DocMind.Application.Services.EvidenceChecks;

public sealed record AtomicEvidenceDiagnostic(
    string CheckName,
    string Status,
    string ReasonCode,
    IReadOnlyList<EvidenceLocation> EvidenceRefs);

public sealed record PreGenEvidenceContext(
    string Query,
    IReadOnlyList<RetrievalResult> Hits,
    IReadOnlyDictionary<Guid, int> DocumentVersions,
    IReadOnlyDictionary<Guid, TruncatedSourceNotice> TruncatedByDoc,
    string? TableCalculation,
    int? RequestedPage,
    string[] ExplicitCodes,
    string[] ExplicitIsoDates);

public sealed record PreGenCheckOutcome(
    IReadOnlyList<EvidenceFactFinding> Findings,
    IReadOnlyList<string> MissingFacts,
    IReadOnlyList<string> ConflictingFacts);

public interface IPreGenEvidenceCheck
{
    string CheckName { get; }
    PreGenCheckOutcome Evaluate(PreGenEvidenceContext ctx);
}

/// <summary>
/// Tier-4 deterministic page coverage check: detects explicitly requested pages that fall
/// outside the indexed page window (<see cref="EvidenceFactStatus.OutsideIndexedPages"/>)
/// or are missing from retrieved hits within the indexed window (<see cref="EvidenceFactStatus.Missing"/>).
/// </summary>
public sealed class PageCoverageCheck : IPreGenEvidenceCheck
{
    public string CheckName => "PageCoverageCheck";

    public PreGenCheckOutcome Evaluate(PreGenEvidenceContext ctx)
    {
        if (ctx.RequestedPage is not int requestedPage)
            return new([], [], []);

        var findings = new List<EvidenceFactFinding>();
        var missing = new List<string>();
        foreach (var group in ctx.Hits.GroupBy(h => h.DocumentId))
        {
            var docId = group.Key;
            var docHits = group.ToArray();
            var fileName = docHits[0].FileName;
            int? version = ctx.DocumentVersions.TryGetValue(docId, out var v) ? v : null;

            if (ctx.TruncatedByDoc.TryGetValue(docId, out var trunc)
                && requestedPage > trunc.IndexedPageCount
                && requestedPage <= trunc.OriginalPageCount)
            {
                findings.Add(new EvidenceFactFinding(
                    "page_coverage",
                    fileName,
                    EvidenceFactStatus.OutsideIndexedPages,
                    $"Requested page {requestedPage} is outside indexed pages 1-{trunc.IndexedPageCount}/{trunc.OriginalPageCount}.",
                    []));
                continue;
            }

            var pageHit = docHits.FirstOrDefault(h => (h.PageNumber ?? h.SourceMeta?.Page) == requestedPage);
            if (pageHit is not null)
            {
                findings.Add(new EvidenceFactFinding(
                    "page_coverage",
                    fileName,
                    EvidenceFactStatus.Verified,
                    $"Requested page {requestedPage} covered in {fileName}.",
                    [EvidenceCheckSyntax.ToLocation(pageHit, version)]));
            }
            else
            {
                findings.Add(new EvidenceFactFinding(
                    "page_coverage",
                    fileName,
                    EvidenceFactStatus.Missing,
                    $"Requested page {requestedPage} not found in retrieved evidence for {fileName}.",
                    []));
                missing.Add($"{fileName}: page {requestedPage}");
            }
        }

        return new(findings, missing, []);
    }
}

/// <summary>
/// Tier-4 syntactic identifier and cross-source same-currency conflict check.
/// Operates solely on formal identifiers (hyphenated and hyphenless codes) and explicit currency
/// amounts without any language-specific commercial keyword blocklists.
/// </summary>
public sealed class ExplicitIdentifierCoverageCheck : IPreGenEvidenceCheck
{
    public string CheckName => "ExplicitIdentifierCoverageCheck";

    public PreGenCheckOutcome Evaluate(PreGenEvidenceContext ctx)
    {
        if (ctx.ExplicitCodes.Length == 0)
            return new([], [], []);

        var findings = new List<EvidenceFactFinding>();
        var missing = new List<string>();
        var conflicting = new List<string>();

        foreach (var code in ctx.ExplicitCodes)
        {
            var matchingHits = ctx.Hits
                .Where(h => EvidenceCheckSyntax.ContainsCodeWithBoundary(h.Content, code))
                .ToArray();

            if (matchingHits.Length == 0)
            {
                var subject = ctx.Hits.Select(h => h.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                    ? ctx.Hits[0].FileName
                    : "scoped_documents";
                findings.Add(new EvidenceFactFinding(
                    "entity_code",
                    subject,
                    EvidenceFactStatus.Missing,
                    $"Identifier '{code}' not found in retrieved evidence.",
                    []));
                missing.Add($"{subject}: {code}");
                continue;
            }

            var verifiedAmountsByDoc = new List<(Guid DocId, string FileName, string Currency, decimal Value, string RawLabel, EvidenceLocation Location)>();
            foreach (var docGroup in matchingHits.GroupBy(h => h.DocumentId))
            {
                var docId = docGroup.Key;
                var docHits = docGroup.ToArray();
                var fileName = docHits[0].FileName;
                int? version = ctx.DocumentVersions.TryGetValue(docId, out var v) ? v : null;

                var verifiedAmount = EvidenceCheckSyntax.FindVerifiedCurrencyAmount(docHits, code);
                if (verifiedAmount is { } found)
                {
                    var loc = EvidenceCheckSyntax.ToLocation(found.Hit, version);
                    verifiedAmountsByDoc.Add((docId, fileName, found.Currency, found.Amount, found.RawLabel, loc));
                    findings.Add(new EvidenceFactFinding(
                        "entity_code",
                        fileName,
                        EvidenceFactStatus.Verified,
                        $"Identifier '{code}' verified with amount {found.RawLabel}.",
                        [loc]));
                }
                else if (docHits.Any(h => h.NeedsReview || OcrAmountReview.Required(h.Content)))
                {
                    var flagged = docHits.First(h => h.NeedsReview || OcrAmountReview.Required(h.Content));
                    findings.Add(new EvidenceFactFinding(
                        "entity_code",
                        fileName,
                        EvidenceFactStatus.Uncertain,
                        $"Identifier '{code}' only appears with superseded or needs-review amounts; excluded from verified value.",
                        [EvidenceCheckSyntax.ToLocation(flagged, version)]));
                }
                else
                {
                    findings.Add(new EvidenceFactFinding(
                        "entity_code",
                        fileName,
                        EvidenceFactStatus.Verified,
                        $"Identifier '{code}' verified in {fileName}.",
                        [EvidenceCheckSyntax.ToLocation(docHits[0], version)]));
                }
            }

            foreach (var byCurrency in verifiedAmountsByDoc.GroupBy(a => a.Currency, StringComparer.OrdinalIgnoreCase))
            {
                var perDoc = byCurrency.GroupBy(a => a.DocId).Select(g => g.First()).ToArray();
                if (perDoc.Length >= 2 && perDoc.Select(a => a.Value).Distinct().Count() >= 2)
                {
                    var detail = string.Join(" vs ", perDoc.Select(a => $"{a.FileName} ({a.RawLabel})"));
                    findings.Add(new EvidenceFactFinding(
                        "numeric_conflict",
                        "cross-source",
                        EvidenceFactStatus.Conflicting,
                        $"Conflicting {byCurrency.Key} amounts for '{code}' across sources: {detail}. Cite all locations without selecting a winner.",
                        perDoc.Select(a => a.Location).ToArray()));
                    conflicting.Add($"{code} ({byCurrency.Key}): {detail}");
                }
            }
        }

        return new(findings, missing, conflicting);
    }
}

/// <summary>
/// Tier-4 syntactic ISO date (<c>YYYY-MM-DD</c>) check verifying explicit dates queried by the user
/// against retrieved hits or deterministic <c>&lt;table_calculation&gt;</c> output.
/// </summary>
public sealed class IsoDateCoverageCheck : IPreGenEvidenceCheck
{
    public string CheckName => "IsoDateCoverageCheck";

    public PreGenCheckOutcome Evaluate(PreGenEvidenceContext ctx)
    {
        if (ctx.ExplicitIsoDates.Length == 0)
            return new([], [], []);

        var findings = new List<EvidenceFactFinding>();
        var missing = new List<string>();
        foreach (var isoDate in ctx.ExplicitIsoDates)
        {
            if (!string.IsNullOrWhiteSpace(ctx.TableCalculation)
                && ctx.TableCalculation.Contains(isoDate, StringComparison.Ordinal))
            {
                var first = ctx.Hits[0];
                int? v = ctx.DocumentVersions.TryGetValue(first.DocumentId, out var ver) ? ver : null;
                findings.Add(new EvidenceFactFinding(
                    "iso_date",
                    first.FileName,
                    EvidenceFactStatus.Verified,
                    $"Date {isoDate} verified via structured table calculation.",
                    [EvidenceCheckSyntax.ToLocation(first, v)]));
                continue;
            }

            var matched = ctx.Hits.FirstOrDefault(h => h.Content.Contains(isoDate, StringComparison.Ordinal));
            if (matched is not null)
            {
                int? v = ctx.DocumentVersions.TryGetValue(matched.DocumentId, out var ver) ? ver : null;
                findings.Add(new EvidenceFactFinding(
                    "iso_date",
                    matched.FileName,
                    EvidenceFactStatus.Verified,
                    $"Date {isoDate} verified in {matched.FileName}.",
                    [EvidenceCheckSyntax.ToLocation(matched, v)]));
            }
            else
            {
                var subject = ctx.Hits[0].FileName;
                findings.Add(new EvidenceFactFinding(
                    "iso_date",
                    subject,
                    EvidenceFactStatus.Missing,
                    $"Date {isoDate} not found in retrieved evidence.",
                    []));
                missing.Add($"{subject}: {isoDate}");
            }
        }

        return new(findings, missing, []);
    }
}
