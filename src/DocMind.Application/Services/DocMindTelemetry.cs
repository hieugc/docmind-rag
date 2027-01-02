using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace DocMind.Application.Services;

public static class DocMindTelemetry
{
    public const string ServiceName = "DocMind.Rag";

    public static readonly ActivitySource ActivitySource = new(ServiceName);
    public static readonly Meter Meter = new(ServiceName);

    public static readonly Counter<long> ChatRequests =
        Meter.CreateCounter<long>("docmind.chat.requests");

    public static readonly Counter<long> QuotaRejected =
        Meter.CreateCounter<long>("docmind.quota.rejected");

    public static readonly Counter<long> RerankerFallback =
        Meter.CreateCounter<long>("docmind.reranker.fallback");

    public static readonly Counter<long> RetryLogDropped =
        Meter.CreateCounter<long>("docmind.retry_log.dropped");

    public static readonly Histogram<double> RetrievalDurationMs =
        Meter.CreateHistogram<double>("docmind.retrieval.duration_ms", "ms");

    public static readonly Histogram<double> FirstTokenDurationMs =
        Meter.CreateHistogram<double>("docmind.chat.ttft_ms", "ms");

    public static readonly Histogram<double> GenerationDurationMs =
        Meter.CreateHistogram<double>("docmind.chat.generation_ms", "ms");

    public static readonly Histogram<double> StepDurationMs =
        Meter.CreateHistogram<double>("docmind.step.duration_ms", "ms");

    public static readonly Counter<long> AiTokens =
        Meter.CreateCounter<long>("docmind.ai.tokens");

    public static readonly Counter<long> PlannerFallback =
        Meter.CreateCounter<long>("docmind.planner.fallback");

    public static readonly Counter<long> OcrValidationFailure =
        Meter.CreateCounter<long>("docmind.ocr.validation_failure");

    public static readonly Counter<long> OcrEscalation =
        Meter.CreateCounter<long>("docmind.ocr.escalation");

    public static readonly Counter<long> ChatFailover =
        Meter.CreateCounter<long>("docmind.chat.failover");

    public static readonly UpDownCounter<long> IngestionQueueDepth =
        Meter.CreateUpDownCounter<long>("docmind.ingestion.queue_depth");
}
