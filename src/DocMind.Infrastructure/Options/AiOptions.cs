namespace DocMind.Infrastructure.Options;

public sealed class AiOptions
{
    public const string SectionName = "Ai";

    public string Provider { get; set; } = "Mock";
    public string? ApiKey { get; set; }
    public string? BaseUrl { get; set; }
    public string ChatModel { get; set; } = "gpt-4o-mini";
    public string EmbeddingModel { get; set; } = "text-embedding-3-small";
    public int EmbeddingDimensions { get; set; } = 1536;
    public bool RequestEmbeddingDimensions { get; set; }
}
