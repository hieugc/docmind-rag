namespace DocMind.Domain.Entities;

public sealed class EvalRun
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public required string Provider { get; init; }
    public bool RerankEnabled { get; init; }
    public int TopK { get; init; }
    public double RecallAtK { get; init; }
    public double MeanReciprocalRank { get; init; }
    public double AvgRetrievalMs { get; init; }
    public double? FaithfulnessScore { get; init; }
    public double? CitationAccuracy { get; init; }
    public required string ReportJson { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
