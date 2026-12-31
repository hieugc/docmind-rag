using DocMind.Application.Services;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace DocMind.Api.Telemetry;

public static class OtlpTelemetryExtensions
{
    public static Uri? ResolveOtlpEndpoint(IConfiguration configuration)
    {
        var raw = configuration["Telemetry:OtlpEndpoint"];
        if (string.IsNullOrWhiteSpace(raw))
            raw = configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException("Telemetry:OtlpEndpoint / OTEL_EXPORTER_OTLP_ENDPOINT must be a valid http or https URI.");
        }

        return endpoint;
    }

    public static bool IsOtlpEnabled(IConfiguration configuration)
        => ResolveOtlpEndpoint(configuration) is not null;

    public static IServiceCollection AddOptionalOtlpTelemetry(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var endpoint = ResolveOtlpEndpoint(configuration);
        if (endpoint is null)
            return services;

        var protocol = string.Equals(configuration["Telemetry:OtlpProtocol"] ?? configuration["OTEL_EXPORTER_OTLP_PROTOCOL"],
            "grpc", StringComparison.OrdinalIgnoreCase)
            ? OtlpExportProtocol.Grpc
            : OtlpExportProtocol.HttpProtobuf;

        services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(DocMindTelemetry.ServiceName))
            .WithTracing(tracing => tracing
                .AddSource(DocMindTelemetry.ServiceName)
                .AddOtlpExporter(opts =>
                {
                    opts.Endpoint = endpoint;
                    opts.Protocol = protocol;
                    opts.ExportProcessorType = ExportProcessorType.Batch;
                    opts.TimeoutMilliseconds = 3000;
                }))
            .WithMetrics(metrics => metrics
                .AddMeter(DocMindTelemetry.ServiceName)
                .AddOtlpExporter(opts =>
                {
                    opts.Endpoint = endpoint;
                    opts.Protocol = protocol;
                    opts.TimeoutMilliseconds = 3000;
                }));

        return services;
    }
}
