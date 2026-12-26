using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace DocMind.IntegrationTests;

internal static class TestPdfEngine
{
    public static void Configure(IServiceCollection services)
    {
        var readiness = services.Single(d => d.ServiceType == typeof(PdfEngineReadiness));
        var parser = services[services.IndexOf(readiness) + 1];
        if (parser.ServiceType != typeof(IDocumentParser))
            throw new InvalidOperationException("Production PDF registration changed; update this fixture.");
        services.Remove(parser);
        services.RemoveAll<PdfEngineReadiness>();
        services.AddSingleton<PdfEngineReadiness, ReadyFixture>();
        services.AddSingleton<IDocumentParser>(sp => new PdfDocumentParser(
            sp.GetRequiredService<IOcrService>(), sp.GetRequiredService<IOcrPageStorage>(),
            sp.GetRequiredService<IOptions<IngestionOptions>>()));
    }

    private sealed class ReadyFixture : PdfEngineReadiness
    {
        public ReadyFixture() : base(null!, null!, Options.Create(new AiOptions())) { }
        public override ValueTask<string?> GetUnavailableReasonAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(null);
    }
}
