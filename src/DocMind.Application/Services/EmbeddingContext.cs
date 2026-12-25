namespace DocMind.Application.Services;

public sealed record EmbeddingContext(string Document, int? Page, string? Section)
{
    public string Prefix(string content)
        => $"[{Document} | {(Page.HasValue ? $"Page {Page}" : "")} | {Section}]\n{content}";
}

public sealed record EmbeddingPolicy(bool ContextualPrefix);

public sealed record RagContextPolicy(int FullContextMaxTokens = 0);

public sealed record ChunkingPolicy(int MaxChars = 800, int OverlapChars = 150);
