using System.Collections.Concurrent;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Infrastructure.Persistence;

public sealed class InMemoryDocumentStore : IDocumentStore
{
    private readonly ConcurrentDictionary<Guid, Notebook> _notebooks = new();
    private readonly ConcurrentDictionary<Guid, KnowledgeDocument> _documents = new();
    private readonly ConcurrentDictionary<Guid, StudioArtifact> _artifacts = new();
    private readonly ConcurrentDictionary<Guid, Note> _notes = new();

    public Task<Notebook> EnsureDefaultNotebookAsync(CancellationToken ct = default)
    {
        var first = _notebooks.Values.OrderBy(n => n.CreatedAtUtc).FirstOrDefault();
        if (first is not null) return Task.FromResult(first);

        var created = new Notebook
        {
            Title = "General Knowledge Base",
            Description = "Default enterprise notebook"
        };
        _notebooks[created.Id] = created;
        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<Notebook>> ListNotebooksAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Notebook>>(
            _notebooks.Values.OrderByDescending(n => n.CreatedAtUtc).ToList());

    public Task<Notebook?> GetNotebookAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult(_notebooks.GetValueOrDefault(id));

    public Task SaveNotebookAsync(Notebook notebook, CancellationToken ct = default)
    {
        _notebooks[notebook.Id] = notebook;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteNotebookAsync(Guid id, CancellationToken ct = default)
    {
        var removed = _notebooks.TryRemove(id, out _);
        if (removed)
        {
            foreach (var docId in _documents.Values.Where(d => d.NotebookId == id).Select(d => d.Id).ToList())
                _documents.TryRemove(docId, out _);
            foreach (var artId in _artifacts.Values.Where(a => a.NotebookId == id).Select(a => a.Id).ToList())
                _artifacts.TryRemove(artId, out _);
            foreach (var noteId in _notes.Values.Where(n => n.NotebookId == id).Select(n => n.Id).ToList())
                _notes.TryRemove(noteId, out _);
        }
        return Task.FromResult(removed);
    }

    public Task<KnowledgeDocument?> FindByHashAsync(string contentHash, Guid notebookId, CancellationToken ct = default)
        => Task.FromResult(_documents.Values.FirstOrDefault(d => d.NotebookId == notebookId && d.ContentHash == contentHash));

    public Task<KnowledgeDocument?> GetAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult(_documents.GetValueOrDefault(id));

    public Task<IReadOnlyList<KnowledgeDocument>> ListAsync(Guid? notebookId = null, CancellationToken ct = default)
    {
        var query = _documents.Values.AsEnumerable();
        if (notebookId.HasValue) query = query.Where(d => d.NotebookId == notebookId.Value);
        IReadOnlyList<KnowledgeDocument> result = query.OrderByDescending(d => d.CreatedAtUtc).ToList();
        return Task.FromResult(result);
    }

    public Task SaveAsync(KnowledgeDocument document, CancellationToken ct = default)
    {
        _documents[document.Id] = document;
        return Task.CompletedTask;
    }

    public Task<bool> SetSelectedAsync(Guid id, bool isSelected, CancellationToken ct = default)
    {
        if (!_documents.TryGetValue(id, out var doc)) return Task.FromResult(false);
        doc.IsSelected = isSelected;
        return Task.FromResult(true);
    }

    public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult(_documents.TryRemove(id, out _));

    public Task<IReadOnlyList<DocumentChunk>> GetChunksByNotebookAsync(
        Guid notebookId,
        IReadOnlyList<Guid>? documentIds = null,
        int limit = 24,
        CancellationToken ct = default)
    {
        var docs = _documents.Values
            .Where(d => d.NotebookId == notebookId && d.Status == DocumentStatus.Indexed)
            .Where(d => documentIds is { Count: > 0 } ? documentIds.Contains(d.Id) : d.IsSelected);

        IReadOnlyList<DocumentChunk> chunks = docs
            .SelectMany(d => d.Chunks)
            .Take(limit)
            .ToList();
        return Task.FromResult(chunks);
    }

    public Task<IReadOnlyList<StudioArtifact>> ListArtifactsAsync(Guid notebookId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StudioArtifact>>(
            _artifacts.Values.Where(a => a.NotebookId == notebookId).OrderByDescending(a => a.CreatedAtUtc).ToList());

    public Task SaveArtifactAsync(StudioArtifact artifact, CancellationToken ct = default)
    {
        _artifacts[artifact.Id] = artifact;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Note>> ListNotesAsync(Guid notebookId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Note>>(
            _notes.Values.Where(n => n.NotebookId == notebookId).OrderByDescending(n => n.CreatedAtUtc).ToList());

    public Task<Note?> GetNoteAsync(Guid noteId, CancellationToken ct = default)
        => Task.FromResult(_notes.GetValueOrDefault(noteId));

    public Task SaveNoteAsync(Note note, CancellationToken ct = default)
    {
        _notes[note.Id] = note;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteNoteAsync(Guid noteId, CancellationToken ct = default)
        => Task.FromResult(_notes.TryRemove(noteId, out _));

    public Task<IReadOnlyList<RetrievalResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK,
        Guid? documentIdFilter = null,
        Guid? notebookId = null,
        IReadOnlyList<Guid>? documentIds = null,
        CancellationToken ct = default)
    {
        var candidateLimit = Math.Max(topK * 3, 15);
        var docs = _documents.Values
            .Where(d => d.Status == DocumentStatus.Indexed)
            .Where(d => !notebookId.HasValue || d.NotebookId == notebookId.Value);

        if (documentIds is { Count: > 0 })
            docs = docs.Where(d => documentIds.Contains(d.Id));
        else if (documentIdFilter.HasValue)
            docs = docs.Where(d => d.Id == documentIdFilter.Value);
        else
            docs = docs.Where(d => d.IsSelected);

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
