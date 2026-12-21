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
    public async Task<Notebook> EnsureDefaultNotebookAsync(CancellationToken ct = default)
    {
        var existing = await db.Notebooks.OrderBy(n => n.CreatedAtUtc).FirstOrDefaultAsync(ct);
        if (existing is not null) return existing;

        var notebook = new Notebook
        {
            Title = "General Knowledge Base",
            Description = "Default enterprise notebook"
        };
        db.Notebooks.Add(notebook);
        await db.SaveChangesAsync(ct);
        return notebook;
    }

    public async Task<IReadOnlyList<Notebook>> ListNotebooksAsync(CancellationToken ct = default)
        => await db.Notebooks.AsNoTracking().OrderByDescending(n => n.CreatedAtUtc).ToListAsync(ct);

    public Task<Notebook?> GetNotebookAsync(Guid id, CancellationToken ct = default)
        => db.Notebooks.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id, ct);

    public async Task SaveNotebookAsync(Notebook notebook, CancellationToken ct = default)
    {
        db.Notebooks.Add(notebook);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteNotebookAsync(Guid id, CancellationToken ct = default)
        => await db.Notebooks.Where(n => n.Id == id).ExecuteDeleteAsync(ct) > 0;

    public Task<KnowledgeDocument?> FindByHashAsync(string contentHash, Guid notebookId, CancellationToken ct = default)
        => db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.NotebookId == notebookId && d.ContentHash == contentHash, ct);

    public Task<KnowledgeDocument?> GetAsync(Guid id, CancellationToken ct = default)
        => db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);

    public async Task<IReadOnlyList<KnowledgeDocument>> ListAsync(Guid? notebookId = null, CancellationToken ct = default)
    {
        var query = db.Documents.AsNoTracking();
        if (notebookId.HasValue) query = query.Where(d => d.NotebookId == notebookId.Value);
        return await query.OrderByDescending(d => d.CreatedAtUtc).ToListAsync(ct);
    }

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

    public async Task<bool> SetSelectedAsync(Guid id, bool isSelected, CancellationToken ct = default)
        => await db.Documents.Where(d => d.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsSelected, isSelected), ct) > 0;

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
        => await db.Documents.Where(d => d.Id == id).ExecuteDeleteAsync(ct) > 0;

    public async Task<IReadOnlyList<DocumentChunk>> GetChunksByNotebookAsync(
        Guid notebookId,
        IReadOnlyList<Guid>? documentIds = null,
        int limit = 24,
        CancellationToken ct = default)
    {
        var query = db.Chunks
            .AsNoTracking()
            .Include(c => c.Document)
            .Where(c => c.Document != null && c.Document.NotebookId == notebookId && c.Document.Status == DocumentStatus.Indexed);

        if (documentIds is { Count: > 0 })
            query = query.Where(c => documentIds.Contains(c.DocumentId));
        else
            query = query.Where(c => c.Document!.IsSelected);

        return await query
            .OrderBy(c => c.DocumentId)
            .ThenBy(c => c.ChunkIndex)
            .Take(limit)
            .Select(c => new DocumentChunk
            {
                Id = c.Id,
                DocumentId = c.DocumentId,
                ChunkIndex = c.ChunkIndex,
                Content = c.Content,
                SectionTitle = c.SectionTitle,
                PageNumber = c.PageNumber,
                TokenEstimate = c.TokenEstimate
            })
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<StudioArtifact>> ListArtifactsAsync(Guid notebookId, CancellationToken ct = default)
        => await db.StudioArtifacts.AsNoTracking()
            .Where(a => a.NotebookId == notebookId)
            .OrderByDescending(a => a.CreatedAtUtc)
            .ToListAsync(ct);

    public async Task SaveArtifactAsync(StudioArtifact artifact, CancellationToken ct = default)
    {
        db.StudioArtifacts.Add(artifact);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<Note>> ListNotesAsync(Guid notebookId, CancellationToken ct = default)
        => await db.Notes.AsNoTracking()
            .Where(n => n.NotebookId == notebookId)
            .OrderByDescending(n => n.CreatedAtUtc)
            .ToListAsync(ct);

    public Task<Note?> GetNoteAsync(Guid noteId, CancellationToken ct = default)
        => db.Notes.FirstOrDefaultAsync(n => n.Id == noteId, ct);

    public async Task SaveNoteAsync(Note note, CancellationToken ct = default)
    {
        var exists = await db.Notes.AnyAsync(n => n.Id == note.Id, ct);
        if (!exists) db.Notes.Add(note);
        else db.Notes.Update(note);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteNoteAsync(Guid noteId, CancellationToken ct = default)
        => await db.Notes.Where(n => n.Id == noteId).ExecuteDeleteAsync(ct) > 0;

    public async Task<IReadOnlyList<RetrievalResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK,
        Guid? documentIdFilter = null,
        Guid? notebookId = null,
        IReadOnlyList<Guid>? documentIds = null,
        CancellationToken ct = default)
    {
        var candidateLimit = Math.Max(topK * 3, 15);
        var queryVector = new Vector(queryEmbedding);

        var baseQuery = db.Chunks
            .AsNoTracking()
            .Include(c => c.Document)
            .Where(c => c.Document != null && c.Document.Status == DocumentStatus.Indexed);

        if (notebookId.HasValue)
            baseQuery = baseQuery.Where(c => c.Document!.NotebookId == notebookId.Value);

        if (documentIds is { Count: > 0 })
            baseQuery = baseQuery.Where(c => documentIds.Contains(c.DocumentId));
        else if (documentIdFilter.HasValue)
            baseQuery = baseQuery.Where(c => c.DocumentId == documentIdFilter.Value);
        else
            baseQuery = baseQuery.Where(c => c.Document!.IsSelected);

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
