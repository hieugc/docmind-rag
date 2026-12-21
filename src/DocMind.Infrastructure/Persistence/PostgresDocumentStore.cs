using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed class PostgresDocumentStore(DocMindDbContext db) : IDocumentStore
{
    public Task<KnowledgeDocument?> FindByHashAsync(string contentHash, CancellationToken ct = default)
        => db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.ContentHash == contentHash, ct);

    public Task<KnowledgeDocument?> GetAsync(Guid id, CancellationToken ct = default)
        => db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);

    public async Task<IReadOnlyList<KnowledgeDocument>> ListAsync(CancellationToken ct = default)
        => await db.Documents.AsNoTracking()
            .OrderByDescending(d => d.CreatedAtUtc)
            .ToListAsync(ct);

    public async Task SaveAsync(KnowledgeDocument document, CancellationToken ct = default)
    {
        db.Documents.Add(document);

        foreach (var chunk in document.Chunks)
        {
            db.Chunks.Add(new DocumentChunkEntity
            {
                Id = chunk.Id,
                DocumentId = document.Id,
                ChunkIndex = chunk.ChunkIndex,
                Content = chunk.Content,
                SectionTitle = chunk.SectionTitle,
                PageNumber = chunk.PageNumber,
                TokenEstimate = chunk.TokenEstimate,
                Embedding = chunk.Embedding is null ? null : new Vector(chunk.Embedding)
            });
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var deleted = await db.Documents.Where(d => d.Id == id).ExecuteDeleteAsync(ct);
        return deleted > 0;
    }

    public async Task<IReadOnlyList<RetrievalResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK,
        Guid? documentIdFilter = null,
        CancellationToken ct = default)
    {
        var candidateLimit = Math.Max(topK * 3, 15);
        var queryVector = new Vector(queryEmbedding);

        var baseQuery = db.Chunks
            .AsNoTracking()
            .Include(c => c.Document)
            .Where(c => c.Document != null && c.Document.Status == DocumentStatus.Indexed);

        if (documentIdFilter.HasValue)
        {
            baseQuery = baseQuery.Where(c => c.DocumentId == documentIdFilter.Value);
        }

        var vectorHits = await baseQuery
            .Where(c => c.Embedding != null)
            .Select(c => new
            {
                c.Id,
                c.DocumentId,
                FileName = c.Document!.FileName,
                c.ChunkIndex,
                c.Content,
                c.SectionTitle,
                c.PageNumber,
                Distance = c.Embedding!.CosineDistance(queryVector)
            })
            .OrderBy(x => x.Distance)
            .Take(candidateLimit)
            .ToListAsync(ct);

        var vectorResults = vectorHits
            .Select(x => new RetrievalResult(
                x.Id,
                x.DocumentId,
                x.FileName,
                x.ChunkIndex,
                x.Content,
                x.SectionTitle,
                x.PageNumber,
                VectorScore: Math.Max(0, 1.0 - x.Distance),
                LexicalScore: 0,
                RrfScore: 0))
            .ToList();

        var lexicalHits = await baseQuery
            .Where(c => EF.Functions.ToTsVector("english", c.Content)
                .Matches(EF.Functions.PlainToTsQuery("english", query)))
            .Select(c => new
            {
                c.Id,
                c.DocumentId,
                FileName = c.Document!.FileName,
                c.ChunkIndex,
                c.Content,
                c.SectionTitle,
                c.PageNumber,
                Rank = (double)EF.Functions.ToTsVector("english", c.Content)
                    .Rank(EF.Functions.PlainToTsQuery("english", query))
            })
            .OrderByDescending(x => x.Rank)
            .Take(candidateLimit)
            .ToListAsync(ct);

        var lexicalResults = lexicalHits
            .Select(x => new RetrievalResult(
                x.Id,
                x.DocumentId,
                x.FileName,
                x.ChunkIndex,
                x.Content,
                x.SectionTitle,
                x.PageNumber,
                VectorScore: 0,
                LexicalScore: x.Rank,
                RrfScore: 0))
            .ToList();

        return ReciprocalRankFusion.Fuse(vectorResults, lexicalResults, topK);
    }
}
