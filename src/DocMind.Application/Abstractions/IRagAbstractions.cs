using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Application.Abstractions;

public interface IDocumentParser
{
    bool CanParse(string fileName, string contentType);
    Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default);
}

public sealed record ParsedSegment(string Text, int? PageNumber, string? SectionTitle);

public interface ITextChunker
{
    IReadOnlyList<ChunkDraft> Chunk(IReadOnlyList<ParsedSegment> segments, int maxChars = 800, int overlapChars = 150);
}

public sealed record ChunkDraft(int Index, string Content, int? PageNumber, string? SectionTitle, int TokenEstimate);

public interface IDocumentStore
{
    Task<KnowledgeDocument?> FindByHashAsync(string contentHash, CancellationToken ct = default);
    Task<KnowledgeDocument?> GetAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<KnowledgeDocument>> ListAsync(CancellationToken ct = default);
    Task SaveAsync(KnowledgeDocument document, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<RetrievalResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK,
        Guid? documentIdFilter = null,
        CancellationToken ct = default);
}
