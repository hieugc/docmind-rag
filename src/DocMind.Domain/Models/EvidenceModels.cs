using System.Text.Json.Serialization;

namespace DocMind.Domain.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EvidenceFactStatus
{
    Verified,
    Missing,
    Conflicting,
    Uncertain,
    OutsideIndexedPages
}

public sealed record EvidenceLocation(
    Guid DocumentId,
    int? DocumentVersion,
    string FileName,
    Guid ChunkId,
    int? Page,
    string? RegionType = null,
    int? Row = null,
    string? Sheet = null);

public sealed record EvidenceFactFinding(
    string FactType,
    string Subject,
    EvidenceFactStatus Status,
    string? Summary,
    IReadOnlyList<EvidenceLocation> Locations)
{
    public bool Equals(EvidenceFactFinding? other)
        => other is not null
            && string.Equals(FactType, other.FactType, StringComparison.Ordinal)
            && string.Equals(Subject, other.Subject, StringComparison.Ordinal)
            && Status == other.Status
            && string.Equals(Summary, other.Summary, StringComparison.Ordinal)
            && Locations.SequenceEqual(other.Locations);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(FactType, StringComparer.Ordinal);
        hash.Add(Subject, StringComparer.Ordinal);
        hash.Add(Status);
        hash.Add(Summary, StringComparer.Ordinal);
        foreach (var loc in Locations) hash.Add(loc);
        return hash.ToHashCode();
    }
}

public sealed record ClaimGroundingSummary(
    int TotalClaims,
    int GroundedClaims,
    double? GroundedRatio,
    bool Gradable,
    int CitedClaims = 0,
    int ContradictedClaims = 0);

public sealed record EvidenceAssessment(
    IReadOnlyList<EvidenceFactFinding> Findings,
    int VerifiedRequiredCount,
    int ApplicableRequiredCount,
    double? EvidenceCoverage,
    bool HasConflicts,
    bool HasUnindexedGap,
    IReadOnlyList<string> MissingFacts,
    IReadOnlyList<string> ConflictingFacts)
{
    public bool Equals(EvidenceAssessment? other)
        => other is not null
            && VerifiedRequiredCount == other.VerifiedRequiredCount
            && ApplicableRequiredCount == other.ApplicableRequiredCount
            && EvidenceCoverage == other.EvidenceCoverage
            && HasConflicts == other.HasConflicts
            && HasUnindexedGap == other.HasUnindexedGap
            && Findings.SequenceEqual(other.Findings)
            && MissingFacts.SequenceEqual(other.MissingFacts, StringComparer.Ordinal)
            && ConflictingFacts.SequenceEqual(other.ConflictingFacts, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(VerifiedRequiredCount);
        hash.Add(ApplicableRequiredCount);
        hash.Add(EvidenceCoverage);
        hash.Add(HasConflicts);
        hash.Add(HasUnindexedGap);
        foreach (var f in Findings) hash.Add(f);
        foreach (var m in MissingFacts) hash.Add(m, StringComparer.Ordinal);
        foreach (var c in ConflictingFacts) hash.Add(c, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
