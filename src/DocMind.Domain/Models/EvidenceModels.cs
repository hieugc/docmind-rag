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
    IReadOnlyList<EvidenceLocation> Locations);

public sealed record ClaimGroundingSummary(
    int TotalClaims,
    int GroundedClaims,
    double? GroundedRatio,
    bool Gradable);

public sealed record EvidenceAssessment(
    IReadOnlyList<EvidenceFactFinding> Findings,
    int VerifiedRequiredCount,
    int ApplicableRequiredCount,
    double? EvidenceCoverage,
    bool HasConflicts,
    bool HasUnindexedGap,
    IReadOnlyList<string> MissingFacts,
    IReadOnlyList<string> ConflictingFacts);
