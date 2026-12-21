using System.Security.Cryptography;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.AI;

public sealed class MockOcrService : ICacheableOcrService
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
        var markdown = TextNormalizer.Normalize(
            $"## OCR Extracted Content ({contextHint})\n\n" +
            "| Field | Value |\n|---|---|\n| Source | Scanned Image ({mimeType}, {imageBytes.Length} bytes) |\n| Status | Extracted via Mock OCR pipeline |");

        return Task.FromResult(new OcrResult(
            MarkdownText: markdown,
            Confidence: 0.65,
            Warning: "Mock OCR mode: review figures before production use."));
    }
}

public sealed class VisionLlmOcrService(
    IChatClient chatClient,
    IServiceScopeFactory scopeFactory,
    IOptions<AiOptions> aiOptions,
    IOptions<AuthOptions> authOptions) : ICacheableOcrService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public Task<OcrResult> ExtractMarkdownAsync(
        byte[] imageBytes,
        string mimeType,
        string contextHint,
        CancellationToken ct = default)
        => ExtractMarkdownAsync(imageBytes, mimeType, contextHint, bypassCache: false, ct);

    public async Task<OcrResult> ExtractMarkdownAsync(
        byte[] imageBytes,
        string mimeType,
        string contextHint,
        bool bypassCache,
        CancellationToken ct = default)
    {
        var imageHash = Convert.ToHexStringLower(SHA256.HashData(imageBytes));
        var provider = aiOptions.Value.Provider;
        var model = aiOptions.Value.ChatModel;
        var tenantId = OcrIngestionScope.CurrentTenantId ?? authOptions.Value.DemoTenantId;

        if (!bypassCache)
        {
            using var readScope = scopeFactory.CreateScope();
            readScope.ServiceProvider.GetService<MutableTenantContext>()?.Set(tenantId, null, "System", true);
            var cacheStore = readScope.ServiceProvider.GetService<IOcrCacheStore>();
            if (cacheStore is not null)
            {
                var cached = await cacheStore.GetAsync(tenantId, imageHash, provider, model, ct);
                if (cached is not null)
                {
                    return new OcrResult(cached.MarkdownText, cached.Confidence, cached.Warning);
                }
            }
        }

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

        OcrResult result;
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
                    result = new OcrResult(TextNormalizer.Normalize(parsed.Markdown), conf);
                    await SaveToCacheAsync(tenantId, imageHash, provider, model, result, ct);
                    return result;
                }
            }
            catch
            {
                // Fall back to raw text below
            }
        }

        result = new OcrResult(TextNormalizer.Normalize(raw), 0.70, "Unstructured Vision OCR response");
        await SaveToCacheAsync(tenantId, imageHash, provider, model, result, ct);
        return result;
    }

    private async Task SaveToCacheAsync(
        Guid tenantId,
        string imageHash,
        string provider,
        string model,
        OcrResult result,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(result.MarkdownText)) return;

        using var writeScope = scopeFactory.CreateScope();
        writeScope.ServiceProvider.GetService<MutableTenantContext>()?.Set(tenantId, null, "System", true);
        var cacheStore = writeScope.ServiceProvider.GetService<IOcrCacheStore>();
        if (cacheStore is null) return;

        await cacheStore.SetAsync(new OcrCacheEntry
        {
            TenantId = tenantId,
            ImageHash = imageHash,
            Provider = provider,
            Model = model,
            MarkdownText = result.MarkdownText,
            Confidence = result.Confidence,
            Warning = result.Warning
        }, ct);
    }

    private sealed record OcrJsonPayload(string? Markdown, double? Confidence);
}
