using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using Microsoft.Extensions.AI;

namespace DocMind.Infrastructure.AI;

public sealed class MockOcrService : IOcrService
{
    public Task<OcrResult> ExtractMarkdownAsync(
        byte[] imageBytes,
        string mimeType,
        string contextHint,
        CancellationToken ct = default)
    {
        var markdown = TextNormalizer.Normalize(
            $"## OCR Extracted Content ({contextHint})\n\n" +
            "| Field | Value |\n|---|---|\n| Source | Scanned Image ({mimeType}, {imageBytes.Length} bytes) |\n| Status | Extracted via Mock OCR pipeline |");

        return Task.FromResult(new OcrResult(
            MarkdownText: markdown,
            Confidence: 0.65,
            Warning: "Mock OCR mode: review figures before production use."));
    }
}

public sealed class VisionLlmOcrService(IChatClient chatClient) : IOcrService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<OcrResult> ExtractMarkdownAsync(
        byte[] imageBytes,
        string mimeType,
        string contextHint,
        CancellationToken ct = default)
    {
        var prompt = $$"""
            Transcribe all text, headings, and tables from this document image ({{contextHint}}) into clean Markdown.
            Preserve numbers, codes, and table columns accurately.
            Return ONLY JSON: { "markdown": "...", "confidence": 0.95 } where confidence is 0.0 to 1.0.
            """;

        var message = new ChatMessage(ChatRole.User,
        [
            new TextContent(prompt),
            new DataContent(imageBytes, mimeType)
        ]);

        var response = await chatClient.GetResponseAsync([message], cancellationToken: ct);
        var raw = response.Text ?? string.Empty;

        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<OcrJsonPayload>(raw[start..(end + 1)], JsonOpts);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.Markdown))
                {
                    var conf = Math.Clamp(parsed.Confidence ?? 0.85, 0.0, 1.0);
                    return new OcrResult(TextNormalizer.Normalize(parsed.Markdown), conf);
                }
            }
            catch
            {
                // Fall back to raw text below
            }
        }

        return new OcrResult(TextNormalizer.Normalize(raw), 0.70, "Unstructured Vision OCR response");
    }

    private sealed record OcrJsonPayload(string? Markdown, double? Confidence);
}
