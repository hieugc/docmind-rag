using System.Text.Json;
using System.Text.Json.Serialization;

namespace DocMind.Domain.Models;

public sealed record DocumentSourceMeta(
    int? Page = null,
    IReadOnlyList<double>? Bbox = null,
    string? Sheet = null,
    int? RowStart = null,
    int? RowEnd = null,
    string? Xpath = null,
    string? FigureUrl = null,
    int? FigureIndex = null,
    string? ExtractionMethod = null,
    string? RegionType = null,
    string? Category = null,
    IReadOnlyList<string>? Tags = null,
    string? ChunkingStrategy = null,
    string? ChunkingStrategyVersion = null,
    int? EndPage = null)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string? Serialize(DocumentSourceMeta? sourceMeta)
        => sourceMeta is null ? null : JsonSerializer.Serialize(sourceMeta, Options);

    public static DocumentSourceMeta? Deserialize(string? json)
        => json is null ? null : JsonSerializer.Deserialize<DocumentSourceMeta>(json, Options);
}
