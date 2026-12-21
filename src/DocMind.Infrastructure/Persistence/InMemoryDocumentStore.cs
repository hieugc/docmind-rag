using System.Collections.Concurrent;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Infrastructure.Persistence;

/// <summary>
/// Thread-safe in-memory document store used for integration tests and zero-DB local smoke runs.
/// Implements cosine similarity + lexical overlap + Reciprocal Rank Fusion (RRF).
/// </summary>
public sealed class InMemoryDocumentStore : IDocumentStore
{
    private readonly ConcurrentDictionary<Guid, KnowledgeDocument> _documents = new();

    public Task<KnowledgeDocument?> FindByHashAsync(string contentHash, CancellationToken ct = default)
        => Task.FromResult(_documents.Values.FirstOrDefault(d => d.ContentHash == contentHash));

    public Task<KnowledgeDocument?> GetAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult(_documents.GetValueOrDefault(id));

    public Task<IReadOnlyList<KnowledgeDocument>> ListAsync(CancellationToken ct = default)
    {
        IReadOnlyList<KnowledgeDocument> result = _documents.Values
            .OrderByDescending(d => d.CreatedAtUtc)
            .ToList();
        return Task.FromResult(result);
    }

    public Task SaveAsync(KnowledgeDocument document, CancellationToken ct = default)
    {
        _documents[document.Id] = document;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult(_documents.TryRemove(id, out _));

    public Task<IReadOnlyList<RetrievalResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK,
        Guid? documentIdFilter = null,
        CancellationToken ct = default)
    {
        var candidateLimit = Math.Max(topK * 3, 15);
        var docs = _documents.Values
            .Where(d => d.Status == DocumentStatus.Indexed)
            .Where(d => !documentIdFilter.HasValue || d.Id == documentIdFilter.Value)
            .ToList();

        var allChunks = docs
            .SelectMany(d => d.Chunks.Select(c => (Doc: d, Chunk: c)))
            .ToList();

        var vectorResults = allChunks
            .Where(x => x.Chunk.Embedding is not null)
            .Select(x => new
            {
                x.Doc,
                x.Chunk,
                Score = CosineSimilarity(queryEmbedding, x.Chunk.Embedding!)
            })
            .OrderByDescending(x => x.Score)
            .Take(candidateLimit)
            .Select(x => new RetrievalResult(
                x.Chunk.Id,
                x.Doc.Id,
                x.Doc.FileName,
                x.Chunk.ChunkIndex,
                x.Chunk.Content,
                x.Chunk.SectionTitle,
                x.Chunk.PageNumber,
                VectorScore: Math.Max(0, x.Score),
                LexicalScore: 0,
                RrfScore: 0))
            .ToList();

        var queryTerms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.Trim(',', '.', '?', '!', ':', ';').ToLowerInvariant())
            .Where(t => t.Length >= 2)
            .Distinct()
            .ToArray();

        var lexicalResults = allChunks
            .Select(x => new
            {
                x.Doc,
                x.Chunk,
                Score = ComputeLexicalScore(x.Chunk.Content, queryTerms)
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(candidateLimit)
            .Select(x => new RetrievalResult(
                x.Chunk.Id,
                x.Doc.Id,
                x.Doc.FileName,
                x.Chunk.ChunkIndex,
                x.Chunk.Content,
                x.Chunk.SectionTitle,
                x.Chunk.PageNumber,
                VectorScore: 0,
                LexicalScore: x.Score,
                RrfScore: 0))
            .ToList();

        return Task.FromResult(ReciprocalRankFusion.Fuse(vectorResults, lexicalResults, topK));
    }

    private static double CosineSimilarity(float[] a, float[] b)
    {
        var len = Math.Min(a.Length, b.Length);
        double dot = 0, magA = 0, magB = 0;
        for (var i = 0; i < len; i++)
        {
            dot += a[i] * b[i];
            magA += a[i] * a[i];
            magB += b[i] * b[i];
        }

        var denom = Math.Sqrt(magA) * Math.Sqrt(magB);
        return denom == 0 ? 0 : dot / denom;
    }

    private static double ComputeLexicalScore(string content, string[] queryTerms)
    {
        if (queryTerms.Length == 0) return 0;
        var lower = content.ToLowerInvariant();
        var hits = queryTerms.Count(term => lower.Contains(term, StringComparison.Ordinal));
        return hits / (double)queryTerms.Length;
    }
}
