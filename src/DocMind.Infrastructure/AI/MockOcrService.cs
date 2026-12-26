using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.AI;

public sealed class MockOcrService(IOptions<IngestionOptions>? options = null) : ICacheableOcrService
{
    public Task<OcrResult> ExtractMarkdownAsync(
        byte[] imageBytes,
        string mimeType,
        string contextHint,
        CancellationToken ct = default)
        => ExtractMarkdownAsync(imageBytes, mimeType, contextHint, bypassCache: false, ct);

    public Task<OcrResult> ExtractMarkdownAsync(
        byte[] imageBytes,
        string mimeType,
        string contextHint,
        bool bypassCache,
        CancellationToken ct = default)
    {
        OcrIngestionScope.CheckFileAllowance(options?.Value.MaxOcrPagesPerFile ?? 30);
        var markdown = TextNormalizer.Normalize(
            $"## OCR Extracted Content ({contextHint})\n\n" +
            "| Field | Value |\n|---|---|\n| Source | Scanned Image ({mimeType}, {imageBytes.Length} bytes) |\n| Status | Extracted via Mock OCR pipeline |");

        return Task.FromResult(new OcrResult(
            MarkdownText: markdown,
            Confidence: 0.65,
            Warning: "Mock OCR mode: review figures before production use."));
    }
}
