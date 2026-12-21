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

    public static readonly Histogram<double> RetrievalDurationMs =
        Meter.CreateHistogram<double>("docmind.retrieval.duration_ms", "ms");
}
