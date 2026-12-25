using System.ClientModel;
using System.Diagnostics;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace DocMind.Api.Endpoints;

public static class AdminSettingsEndpoints
{
    public static void MapAdminSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/settings", async (ISystemSettingsProvider provider, CancellationToken ct) =>
        {
            var snapshot = await provider.GetSnapshotAsync(ct);
            return Results.Ok(snapshot);
        });

        app.MapPut("/api/admin/settings", async (
            JsonElement payload,
            ISystemSettingsProvider provider,
            CancellationToken ct) =>
        {
            if (payload.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { error = "Request body must be a JSON object." });

            try
            {
                var patch = ParsePatch(payload);
                var snapshot = await provider.UpdateAsync(patch, ct);
                return Results.Ok(snapshot);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (FormatException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/admin/settings/reset", async (ISystemSettingsProvider provider, CancellationToken ct) =>
        {
            var snapshot = await provider.ResetToDefaultsAsync(ct);
            return Results.Ok(snapshot);
        });

        app.MapPost("/api/admin/settings/test-ai", async (
            IServiceProvider sp,
            PdfEngineReadiness readiness,
            IOptions<AiOptions> aiOptions,
            IOptions<EmbeddingOptions> embeddingOptions,
            CancellationToken ct) =>
        {
            var ai = aiOptions.Value;
            var emb = embeddingOptions.Value;
            var pdfEngine = new { ready = readiness.UnavailableReason is null, reason = readiness.UnavailableReason };
            var chatResult = await ProbeChatAsync(sp, ai, ct);
            var embResult = await ProbeEmbeddingAsync(sp, ai, emb, ct);
            return Results.Ok(new { pdfEngine, chat = chatResult, embedding = embResult });
        }).RequireRateLimiting("rag-api");
    }

    private sealed record AiServiceProbeResult(
        bool Ok,
        string Mode,
        string Provider,
        string Model,
        string Status,
        int? HttpStatus,
        long LatencyMs,
        string Detail,
        int? Dimensions = null);

    private static async Task<AiServiceProbeResult> ProbeChatAsync(IServiceProvider sp, AiOptions ai, CancellationToken ct)
    {
        var isMock = ai.Provider.Equals("Mock", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(ai.ApiKey);
        if (isMock)
            return new AiServiceProbeResult(true, "Mock", "Mock", "Mock", "mock_mode", null, 0,
                "Mock mode active (set Ai__Provider and Ai__ApiKey to verify live API connectivity).");

        var sw = Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var chat = sp.GetRequiredKeyedService<IChatClient>("bounded-retry");
            await chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Reply with OK.")],
                new ChatOptions { MaxOutputTokens = 8 },
                timeoutCts.Token);
            sw.Stop();
            return new AiServiceProbeResult(true, "Live", ai.Provider, ai.ChatModel, "ok", 200,
                sw.ElapsedMilliseconds, "Chat/Vision endpoint reachable.");
        }
        catch (ClientResultException ex)
        {
            sw.Stop();
            return new AiServiceProbeResult(false, "Live", ai.Provider, ai.ChatModel,
                ex.Status > 0 ? $"http_{ex.Status}" : "client_error",
                ex.Status > 0 ? ex.Status : null,
                sw.ElapsedMilliseconds,
                FormatHttpHint("Chat/Vision check", ex.Status));
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            var code = ex.StatusCode is { } sc ? (int)sc : 0;
            return new AiServiceProbeResult(false, "Live", ai.Provider, ai.ChatModel,
                code > 0 ? $"http_{code}" : "network_error",
                code > 0 ? code : null,
                sw.ElapsedMilliseconds,
                FormatHttpHint("Chat/Vision check", code));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new AiServiceProbeResult(false, "Live", ai.Provider, ai.ChatModel, "timeout", null,
                sw.ElapsedMilliseconds, "Chat/Vision check timed out after 15s.");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new AiServiceProbeResult(false, "Live", ai.Provider, ai.ChatModel, ex.GetType().Name, null,
                sw.ElapsedMilliseconds, $"{ex.GetType().Name}: Chat/Vision check failed.");
        }
    }

    private static async Task<AiServiceProbeResult> ProbeEmbeddingAsync(
        IServiceProvider sp,
        AiOptions ai,
        EmbeddingOptions emb,
        CancellationToken ct)
    {
        var resolved = ResolvedEmbeddingSettings.Resolve(ai, emb);
        if (resolved.IsMock)
            return new AiServiceProbeResult(true, "Mock", "Mock", "Mock", "mock_mode", null, 0,
                "Mock embeddings active.", resolved.Dimensions);
        if (string.IsNullOrWhiteSpace(resolved.ApiKey))
            return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model, "missing_api_key", null, 0,
                "Embedding:ApiKey is required.", 0);

        var sw = Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var embeddings = sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            var result = await embeddings.GenerateAsync(["DocMind diagnostic ping"], cancellationToken: timeoutCts.Token);
            sw.Stop();
            var dims = result.Count > 0 ? result[0].Vector.Length : 0;
            if (dims != 1536)
                return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model, "dimension_mismatch",
                    200, sw.ElapsedMilliseconds, $"Expected 1536 dimensions, received {dims}.", dims);
            return new AiServiceProbeResult(true, "Live", resolved.Provider, resolved.Model, "ok", 200,
                sw.ElapsedMilliseconds, $"Embedding endpoint reachable ({dims} dims).", dims);
        }
        catch (ClientResultException ex)
        {
            sw.Stop();
            return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model,
                ex.Status > 0 ? $"http_{ex.Status}" : "client_error",
                ex.Status > 0 ? ex.Status : null,
                sw.ElapsedMilliseconds,
                FormatHttpHint("Embedding check", ex.Status), 0);
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            var code = ex.StatusCode is { } sc ? (int)sc : 0;
            return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model,
                code > 0 ? $"http_{code}" : "network_error",
                code > 0 ? code : null,
                sw.ElapsedMilliseconds,
                FormatHttpHint("Embedding check", code), 0);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model, "timeout", null,
                sw.ElapsedMilliseconds, "Embedding check timed out after 15s.", 0);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model, ex.GetType().Name, null,
                sw.ElapsedMilliseconds, $"{ex.GetType().Name}: Embedding check failed.", 0);
        }
    }

    private static string FormatHttpHint(string subject, int status) => status switch
    {
        401 => $"{subject} returned HTTP 401 (check API key).",
        403 => $"{subject} returned HTTP 403 (check API key permissions or organization access).",
        404 => $"{subject} returned HTTP 404 (check model name or endpoint base URL).",
        400 => $"{subject} returned HTTP 400 (check model compatibility and request parameters).",
        429 => $"{subject} returned HTTP 429 (upstream rate limit or quota exceeded).",
        >= 500 => $"{subject} returned HTTP {status} (upstream server error).",
        > 0 => $"{subject} returned HTTP {status}.",
        _ => $"{subject} failed on network transport."
    };

    private static SystemSettingsPatch ParsePatch(JsonElement root)
        => new(
            ReadOptionalInt(root, "renderScalePx"),
            ReadOptionalInt(root, "popplerTimeoutSeconds"),
            ReadOptionalDouble(root, "layoutConfidenceThreshold"),
            ReadOptionalInt(root, "regionCropPaddingPx"),
            ReadOptionalInt(root, "maxRegionsPerBatch"),
            ReadOptionalInt(root, "maxRegionsPerPage"),
            ReadOptionalDouble(root, "needsReviewThreshold"),
            ReadOptionalInt(root, "visionOcrTimeoutSeconds"),
            ReadOptionalInt(root, "maxOcrParallelism"),
            ReadOptionalInt(root, "maxOcrPagesPerFile"),
            ReadOptionalInt(root, "maxOcrPagesPerDay"),
            ReadOptionalInt(root, "inspectorListLimit"),
            ReadOptionalLong(root, "maxDiagnosticsBytes"),
            ReadOptionalInt(root, "defaultMaxDocumentsPerAccount"));

    private static OptionalPatch<int?> ReadOptionalInt(JsonElement root, string name)
    {
        if (!TryGetPropertyIgnoreCase(root, name, out var prop))
            return default;
        if (prop.ValueKind == JsonValueKind.Null)
            return OptionalPatch<int?>.Set(null);
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var val))
            throw new FormatException($"Field '{name}' must be an integer or null.");
        return OptionalPatch<int?>.Set(val);
    }

    private static OptionalPatch<long?> ReadOptionalLong(JsonElement root, string name)
    {
        if (!TryGetPropertyIgnoreCase(root, name, out var prop))
            return default;
        if (prop.ValueKind == JsonValueKind.Null)
            return OptionalPatch<long?>.Set(null);
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out var val))
            throw new FormatException($"Field '{name}' must be an integer or null.");
        return OptionalPatch<long?>.Set(val);
    }

    private static OptionalPatch<double?> ReadOptionalDouble(JsonElement root, string name)
    {
        if (!TryGetPropertyIgnoreCase(root, name, out var prop))
            return default;
        if (prop.ValueKind == JsonValueKind.Null)
            return OptionalPatch<double?>.Set(null);
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetDouble(out var val))
            throw new FormatException($"Field '{name}' must be a number or null.");
        return OptionalPatch<double?>.Set(val);
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value))
            return true;
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
