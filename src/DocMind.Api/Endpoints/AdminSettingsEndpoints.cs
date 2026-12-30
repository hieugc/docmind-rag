using System.ClientModel;
using System.Diagnostics;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.AI;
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

        app.MapPost("/api/admin/settings/reset", async (
            HttpRequest request,
            ISystemSettingsProvider provider,
            CancellationToken ct) =>
        {
            var confirmReindex = string.Equals(request.Query["confirmReindex"], "true", StringComparison.OrdinalIgnoreCase);
            if (!confirmReindex && request.ContentLength is > 0)
            {
                try
                {
                    using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
                    if (body.RootElement.ValueKind == JsonValueKind.Object
                        && body.RootElement.TryGetProperty("confirmReindex", out var flag)
                        && flag.ValueKind == JsonValueKind.True)
                    {
                        confirmReindex = true;
                    }
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "Invalid JSON payload." });
                }
            }

            try
            {
                var snapshot = await provider.ResetToDefaultsAsync(confirmReindex, ct);
                return Results.Ok(snapshot);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/admin/settings/reindex-pending", async (
            HttpRequest request,
            IReembedService reembedService,
            CancellationToken ct) =>
        {
            var maxDocuments = 10;
            if (int.TryParse(request.Query["maxDocuments"], out var queryLimit))
                maxDocuments = Math.Clamp(queryLimit, 1, 50);
            else if (request.ContentLength is > 0)
            {
                try
                {
                    using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
                    if (body.RootElement.ValueKind == JsonValueKind.Object
                        && TryGetPropertyIgnoreCase(body.RootElement, "maxDocuments", out var prop)
                        && prop.ValueKind == JsonValueKind.Number
                        && prop.TryGetInt32(out var bodyLimit))
                    {
                        maxDocuments = Math.Clamp(bodyLimit, 1, 50);
                    }
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "Invalid JSON payload." });
                }
            }

            try
            {
                var result = await reembedService.ReembedPendingAsync(maxDocuments, ct);
                return Results.Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireRateLimiting("rag-api");

        app.MapPost("/api/admin/settings/test-ai", async (
            IServiceProvider sp,
            AiModelRouter router,
            PdfEngineReadiness readiness,
            CancellationToken ct) =>
        {
            var pdfReason = await readiness.GetUnavailableReasonAsync(ct);
            var pdfEngine = new { ready = pdfReason is null, reason = pdfReason };
            var ocrResult = await ProbeRoleChatAsync(router, AiRoutingRole.VisionOcr, "Vision OCR", ct);
            var chatResult = await ProbeRoleChatAsync(router, AiRoutingRole.Chat, "Chat/RAG", ct);
            var embResult = await ProbeEmbeddingAsync(sp, router, ct);
            return Results.Ok(new { pdfEngine, ocr = ocrResult, chat = chatResult, embedding = embResult });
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

    private static async Task<AiServiceProbeResult> ProbeRoleChatAsync(
        AiModelRouter router,
        AiRoutingRole role,
        string subject,
        CancellationToken ct)
    {
        var resolved = await router.ResolveRoleSettingsAsync(role, ct);
        if (resolved.IsMock)
            return new AiServiceProbeResult(true, "Mock", "Mock", "Mock", "mock_mode", null, 0,
                $"Mock mode active for {subject}.");

        var sw = Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var client = await router.GetChatClientAsync(role, boundedNoSdkRetry: true, timeoutCts.Token);
            await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Reply with OK.")],
                new ChatOptions { MaxOutputTokens = 8 },
                timeoutCts.Token);
            sw.Stop();
            return new AiServiceProbeResult(true, "Live", resolved.Provider, resolved.Model, "ok", 200,
                sw.ElapsedMilliseconds, $"{subject} endpoint reachable.");
        }
        catch (ClientResultException ex)
        {
            sw.Stop();
            return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model,
                ex.Status > 0 ? $"http_{ex.Status}" : "client_error",
                ex.Status > 0 ? ex.Status : null,
                sw.ElapsedMilliseconds,
                FormatHttpHint($"{subject} check", ex.Status));
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            var code = ex.StatusCode is { } sc ? (int)sc : 0;
            return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model,
                code > 0 ? $"http_{code}" : "network_error",
                code > 0 ? code : null,
                sw.ElapsedMilliseconds,
                FormatHttpHint($"{subject} check", code));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model, "timeout", null,
                sw.ElapsedMilliseconds, $"{subject} check timed out after 15s.");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model, ex.GetType().Name, null,
                sw.ElapsedMilliseconds, $"{ex.GetType().Name}: {subject} check failed.");
        }
    }

    private static async Task<AiServiceProbeResult> ProbeEmbeddingAsync(
        IServiceProvider sp,
        AiModelRouter router,
        CancellationToken ct)
    {
        var resolved = await router.ResolveEmbeddingSettingsAsync(ct);
        if (resolved.IsMock)
            return new AiServiceProbeResult(true, "Mock", "Mock", "Mock", "mock_mode", null, 0,
                "Mock embeddings active.", resolved.Dimensions);
        if (string.IsNullOrWhiteSpace(resolved.ApiKey))
            return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model, "missing_api_key", null, 0,
                $"Embedding API key is required for {resolved.Provider}.", 0);

        var sw = Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var embeddings = sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            var probeOptions = new EmbeddingGenerationOptions
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [DocMind.Infrastructure.AI.CachingEmbeddingGenerator.BypassPropertyKey] = true }
            };
            var result = await embeddings.GenerateAsync(["DocMind diagnostic ping"], probeOptions, timeoutCts.Token);
            sw.Stop();
            var dims = result.Count > 0 ? result[0].Vector.Length : 0;
            if (dims != 1536)
                return new AiServiceProbeResult(false, "Live", resolved.Provider, resolved.Model, "dimension_mismatch",
                    200, sw.ElapsedMilliseconds, $"Expected 1536 dimensions for pgvector HNSW, received {dims}.", dims);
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
            ReadOptionalInt(root, "defaultMaxDocumentsPerAccount"),
            ReadOptionalString(root, "ocrProvider"),
            ReadOptionalString(root, "ocrModel"),
            ReadOptionalString(root, "chatProvider"),
            ReadOptionalString(root, "chatModel"),
            ReadOptionalInt(root, "chatContextWindowTokens"),
            ReadOptionalInt(root, "chatMaxOutputTokens"),
            ReadOptionalInt(root, "fullContextMaxTokens"),
            ReadOptionalString(root, "embeddingProvider"),
            ReadOptionalString(root, "embeddingModel"),
            TryGetPropertyIgnoreCase(root, "confirmReindex", out var cr) && cr.ValueKind == JsonValueKind.True);

    private static OptionalPatch<string?> ReadOptionalString(JsonElement root, string name)
    {
        if (!TryGetPropertyIgnoreCase(root, name, out var prop))
            return default;
        if (prop.ValueKind == JsonValueKind.Null)
            return OptionalPatch<string?>.Set(null);
        if (prop.ValueKind != JsonValueKind.String)
            throw new FormatException($"Field '{name}' must be a string or null.");
        return OptionalPatch<string?>.Set(prop.GetString());
    }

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
