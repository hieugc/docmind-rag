using System.Text.Json;
using DocMind.Application.Abstractions;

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
    }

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
            ReadOptionalLong(root, "maxDiagnosticsBytes"));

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
