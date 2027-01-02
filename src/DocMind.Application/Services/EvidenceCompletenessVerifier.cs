using System.Text.RegularExpressions;
using DocMind.Application.Services.EvidenceChecks;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

/// <summary>
/// Orchestrates domain-agnostic Tier-4 atomic verification checks before answer generation
/// (<see cref="PageCoverageCheck"/>, <see cref="ExplicitIdentifierCoverageCheck"/>, <see cref="IsoDateCoverageCheck"/>)
/// and after generation (<see cref="CitationBoundsCheck"/>, <see cref="ArithmeticSafeNumericCheck"/>).
/// Contains zero natural-language keyword blocklists (docs/RAG-CONVENTIONS.md Convention 5).
/// </summary>
public static partial class EvidenceCompletenessVerifier
{
    private static readonly IPreGenEvidenceCheck[] PreGenChecks =
    [
        new PageCoverageCheck(),
        new ExplicitIdentifierCoverageCheck(),
        new IsoDateCoverageCheck()
    ];

    public static EvidenceAssessment? Assess(
        string query,
        IReadOnlyList<RetrievalResult> hits,
        IReadOnlyList<KnowledgeDocument>? scopedDocs = null,
        IReadOnlyList<TruncatedSourceNotice>? truncatedSources = null,
        string? tableCalculation = null)
    {
        if (string.IsNullOrWhiteSpace(query) || hits.Count == 0)
            return null;

        var requestedPage = EvidenceCheckSyntax.ExtractRequestedPage(query);
        var explicitCodes = EvidenceCheckSyntax.ExtractExplicitCodes(query);
        var explicitIsoDates = EvidenceCheckSyntax.ExtractExplicitIsoDates(query);
        if (requestedPage is null && explicitCodes.Length == 0 && explicitIsoDates.Length == 0)
            return null;

        var versions = (scopedDocs ?? [])
            .GroupBy(d => d.Id)
            .ToDictionary(g => g.Key, g => g.First().Version);
        var truncatedByDoc = (truncatedSources ?? [])
            .GroupBy(t => t.DocumentId)
            .ToDictionary(g => g.Key, g => g.First());

        var ctx = new PreGenEvidenceContext(
            query, hits, versions, truncatedByDoc, tableCalculation,
            requestedPage, explicitCodes, explicitIsoDates);

        var findings = new List<EvidenceFactFinding>();
        var missingFacts = new List<string>();
        var conflictingFacts = new List<string>();

        foreach (var check in PreGenChecks)
        {
            var outcome = check.Evaluate(ctx);
            findings.AddRange(outcome.Findings);
            missingFacts.AddRange(outcome.MissingFacts);
            conflictingFacts.AddRange(outcome.ConflictingFacts);
        }

        if (findings.Count == 0)
            return null;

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

    public static ClaimGroundingSummary VerifyAnswerClaims(
        string answer,
        IReadOnlyList<Citation> citations,
        IReadOnlyList<RetrievalResult>? retrievedHits = null,
        string? tableCalculation = null)
    {
        if (string.IsNullOrWhiteSpace(answer))
            return new ClaimGroundingSummary(0, 0, null, false, 0, 0);

        var maxCitation = citations.Count;
        var segments = SplitClaimSentences(answer);
        if (segments.Count == 0)
            return new ClaimGroundingSummary(0, 0, null, false, 0, 0);

        var fullContentByChunk = retrievedHits is { Count: > 0 }
            ? retrievedHits
                .GroupBy(h => h.ChunkId)
                .ToDictionary(g => g.Key, g => g.First().Content)
            : null;

        var cited = 0;
        var grounded = 0;
        var contradicted = 0;
        foreach (var claim in segments)
        {
            var validIndices = CitationBoundsCheck.ExtractValidIndices(claim, maxCitation);
            if (validIndices.Length == 0)
                continue;

            cited++;
            var citedContents = validIndices
                .Select(idx =>
                {
                    var citation = citations[idx - 1];
                    if (fullContentByChunk is not null && fullContentByChunk.TryGetValue(citation.ChunkId, out var full)
                        && !string.IsNullOrWhiteSpace(full))
                    {
                        return full;
                    }
                    return citation.Snippet ?? string.Empty;
                })
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .ToArray();

            if (ArithmeticSafeNumericCheck.HasDirectNumericContradiction(claim, citedContents, tableCalculation))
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

    public static string[] ExtractExplicitQueryCodes(string query)
        => EvidenceCheckSyntax.ExtractExplicitCodes(query);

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
                if (trimmed.Length == 0) continue;

                // Models frequently place inline citations immediately after sentence-ending punctuation
                // (e.g. "92.400.000 VND. [7][8]"); re-attach those leading markers to the preceding claim.
                var leadingCitations = LeadingCitationGroupRegex().Match(trimmed);
                if (leadingCitations.Success && claims.Count > 0)
                {
                    claims[^1] = $"{claims[^1]} {leadingCitations.Value.Trim()}";
                    trimmed = trimmed[leadingCitations.Length..].Trim();
                }

                if (trimmed.Length >= 12)
                    claims.Add(trimmed);
            }
        }
        return claims;
    }

    [GeneratedRegex(@"(?<=[.!?。！？])\s+", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceSplitRegex();

    [GeneratedRegex(@"^(?:\[\d+\]\s*)+", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingCitationGroupRegex();
}
