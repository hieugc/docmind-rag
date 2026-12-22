using System.Collections.Concurrent;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Infrastructure.Persistence;

public sealed class InMemoryStoreState
{
    public ConcurrentDictionary<Guid, Notebook> Notebooks { get; } = new();
    public ConcurrentDictionary<Guid, KnowledgeDocument> Documents { get; } = new();
    public ConcurrentDictionary<Guid, StudioArtifact> Artifacts { get; } = new();
    public ConcurrentDictionary<Guid, Note> Notes { get; } = new();
    public ConcurrentDictionary<Guid, IngestionJob> Jobs { get; } = new();
    public ConcurrentDictionary<Guid, ProvisionedAccount> Accounts { get; } = new();
    public ConcurrentDictionary<Guid, ChatSession> ChatSessions { get; } = new();
    public ConcurrentDictionary<Guid, StoredChatMessage> ChatMessages { get; } = new();
    public ConcurrentDictionary<Guid, EvalRun> EvalRuns { get; } = new();
    public ConcurrentDictionary<string, OcrCacheEntry> OcrCache { get; } = new(StringComparer.Ordinal);
    public object QuotaLock { get; } = new();
    internal ConcurrentDictionary<(Guid TenantId, Guid DocumentId), ObjectDeletionIntent> ObjectDeletions { get; } = new();
    internal object TreeLock { get; } = new();
    public Dictionary<(Guid TenantId, DateOnly Day), int> OcrPagesUsed { get; } = new();
}

public sealed partial class InMemoryDocumentStore(ITenantContext tenantContext, InMemoryStoreState state, TimeProvider? timeProvider = null) : IDocumentStore, IOcrCacheStore, IPageChunkStore, IOcrUsageStore, IDocumentTreeStore, IStructuredTableStore
{
    private ConcurrentDictionary<Guid, Notebook> _notebooks => state.Notebooks;
    private ConcurrentDictionary<Guid, KnowledgeDocument> _documents => state.Documents;
    private ConcurrentDictionary<Guid, StudioArtifact> _artifacts => state.Artifacts;
    private ConcurrentDictionary<Guid, Note> _notes => state.Notes;
    private ConcurrentDictionary<Guid, IngestionJob> _jobs => state.Jobs;
    private ConcurrentDictionary<Guid, ProvisionedAccount> _accounts => state.Accounts;
    private object _quotaLock => state.QuotaLock;

    private Guid CurrentTenantId => tenantContext.TenantId;

    public Task<bool> TryReservePageAsync(DateOnly utcDay, int pageLimit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_quotaLock)
        {
            var key = (CurrentTenantId, utcDay);
            var used = state.OcrPagesUsed.GetValueOrDefault(key);
            if (used >= pageLimit) return Task.FromResult(false);
            state.OcrPagesUsed[key] = used + 1;
            return Task.FromResult(true);
        }
    }

    public Task<Notebook> EnsureDefaultNotebookAsync(CancellationToken ct = default)
    {
        var first = _notebooks.Values
            .Where(n => n.TenantId == CurrentTenantId)
            .OrderBy(n => n.CreatedAtUtc)
            .FirstOrDefault();
        if (first is not null) return Task.FromResult(first);

        var created = new Notebook
        {
            TenantId = CurrentTenantId,
            Title = "General Knowledge Base",
            Description = "Default enterprise notebook"
        };
        _notebooks[created.Id] = created;
        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<Notebook>> ListNotebooksAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Notebook>>(
            _notebooks.Values
                .Where(n => n.TenantId == CurrentTenantId)
                .OrderByDescending(n => n.CreatedAtUtc)
                .ToList());

    public Task<Notebook?> GetNotebookAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult(_notebooks.TryGetValue(id, out var nb) && nb.TenantId == CurrentTenantId ? nb : null);

    public Task SaveNotebookAsync(Notebook notebook, CancellationToken ct = default)
    {
        if (notebook.TenantId == Guid.Empty) notebook.TenantId = CurrentTenantId;
        _notebooks[notebook.Id] = notebook;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteNotebookAsync(Guid id, CancellationToken ct = default)
    {
        lock (state.TreeLock)
        {
            if (!_notebooks.TryGetValue(id, out var nb) || nb.TenantId != CurrentTenantId)
                return Task.FromResult(false);

            var removed = _notebooks.TryRemove(id, out _);
            if (removed)
            {
                foreach (var docId in _documents.Values.Where(d => d.NotebookId == id && d.TenantId == CurrentTenantId).Select(d => d.Id).ToList())
                {
                    _documents.TryRemove(docId, out _);
                    AddObjectDeletion(docId);
                    foreach (var job in _jobs.Values.Where(job => job.DocumentId == docId && job.TenantId == CurrentTenantId))
                        _jobs.TryRemove(job.Id, out _);
                }
                foreach (var artId in _artifacts.Values.Where(a => a.NotebookId == id && a.TenantId == CurrentTenantId).Select(a => a.Id).ToList())
                    _artifacts.TryRemove(artId, out _);
                foreach (var noteId in _notes.Values.Where(n => n.NotebookId == id && n.TenantId == CurrentTenantId).Select(n => n.Id).ToList())
                    _notes.TryRemove(noteId, out _);
            }
            return Task.FromResult(removed);
        }
    }

    public Task<KnowledgeDocument?> FindByHashAsync(string contentHash, Guid notebookId, CancellationToken ct = default)
        => Task.FromResult(_documents.Values.FirstOrDefault(
            d => d.TenantId == CurrentTenantId && d.NotebookId == notebookId && d.ContentHash == contentHash));

    public Task<KnowledgeDocument?> GetAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult(_documents.TryGetValue(id, out var doc) && doc.TenantId == CurrentTenantId ? doc : null);

    public Task<IReadOnlyList<KnowledgeDocument>> ListAsync(Guid? notebookId = null, CancellationToken ct = default)
    {
        var query = _documents.Values.Where(d => d.TenantId == CurrentTenantId);
        if (notebookId.HasValue) query = query.Where(d => d.NotebookId == notebookId.Value);
        IReadOnlyList<KnowledgeDocument> result = query.OrderByDescending(d => d.CreatedAtUtc).ToList();
        return Task.FromResult(result);
    }

    public Task SaveAsync(KnowledgeDocument document, CancellationToken ct = default)
    {
        lock (state.TreeLock)
        {
            if (document.TenantId == Guid.Empty) document.TenantId = CurrentTenantId;
            if (string.IsNullOrEmpty(document.LogicalDocKey))
                document.LogicalDocKey = DocumentVersionKey.FromFileName(document.FileName);
            _documents[document.Id] = document;
            return Task.CompletedTask;
        }
    }

    public Task UpdateDocumentStatusAsync(Guid documentId, DocumentStatus status, int chunkCount, string? errorMessage = null, CancellationToken ct = default)
    {
        if (_documents.TryGetValue(documentId, out var doc) && doc.TenantId == CurrentTenantId)
        {
            doc.Status = status;
            doc.ChunkCount = chunkCount;
            doc.ErrorMessage = errorMessage;
        }
        return Task.CompletedTask;
    }

    public Task<bool> SetSelectedAsync(Guid id, bool isSelected, CancellationToken ct = default)
    {
        if (!_documents.TryGetValue(id, out var doc) || doc.TenantId != CurrentTenantId)
            return Task.FromResult(false);
        doc.IsSelected = isSelected;
        return Task.FromResult(true);
    }

    public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        if (!_documents.TryGetValue(id, out var doc) || doc.TenantId != CurrentTenantId)
            return Task.FromResult(false);
        lock (state.TreeLock)
        {
            if (!_documents.TryRemove(id, out _)) return Task.FromResult(false);
            AddObjectDeletion(id);
            foreach (var job in _jobs.Values.Where(job => job.DocumentId == id && job.TenantId == CurrentTenantId))
                _jobs.TryRemove(job.Id, out _);
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<DocumentChunk>> GetChunksByNotebookAsync(
        Guid notebookId,
        IReadOnlyList<Guid>? documentIds = null,
        int limit = 24,
        CancellationToken ct = default,
        IReadOnlyList<Guid>? selectedNodeIds = null)
    {
        lock (state.TreeLock)
        {
            var scope = new RetrievalScope(notebookId, null, documentIds, selectedNodeIds);
            IReadOnlyList<DocumentChunk> chunks = _documents.Values.Where(doc => doc.TenantId == CurrentTenantId && scope.Allows(doc))
                .OrderBy(doc => doc.Id)
                .SelectMany(doc => ScopedChunks(doc, selectedNodeIds).OrderBy(chunk => chunk.ChunkIndex))
                .Take(limit)
                .ToList();
            return Task.FromResult(chunks);
        }
    }

    public Task<IReadOnlyList<DocumentChunk>> ListChunksByDocumentAsync(Guid documentId, CancellationToken ct = default)
    {
        if (!_documents.TryGetValue(documentId, out var doc) || doc.TenantId != CurrentTenantId)
            return Task.FromResult<IReadOnlyList<DocumentChunk>>([]);

        IReadOnlyList<DocumentChunk> result = doc.Chunks.OrderBy(c => c.ChunkIndex).ToList();
        return Task.FromResult(result);
    }

    public Task<DocumentChunk?> UpdateChunkAsync(
        Guid chunkId,
        string content,
        float[] embedding,
        int tokenEstimate,
        bool needsReview,
        CancellationToken ct = default)
    {
        lock (state.TreeLock)
        {
            foreach (var doc in _documents.Values.Where(d => d.TenantId == CurrentTenantId))
            {
                var chunk = doc.Chunks.FirstOrDefault(c => c.Id == chunkId);
                if (chunk is not null)
                {
                    chunk.Content = content;
                    chunk.Embedding = embedding;
                    chunk.TokenEstimate = tokenEstimate;
                    chunk.NeedsReview = needsReview;
                    InvalidateSummaries(doc, [chunk.NodeId]);
                    return Task.FromResult<DocumentChunk?>(chunk);
                }
            }

            return Task.FromResult<DocumentChunk?>(null);
        }
    }

    public Task<IReadOnlyList<DocumentChunk>?> ReplacePageChunksAsync(
        Guid documentId,
        int pageNumber,
        IReadOnlyList<DocumentChunk> newPageChunks,
        CancellationToken ct = default,
        IReadOnlyList<DocumentNode>? proposedNodes = null)
    {
        lock (state.TreeLock)
        {
            if (!_documents.TryGetValue(documentId, out var doc) || doc.TenantId != CurrentTenantId)
                return Task.FromResult<IReadOnlyList<DocumentChunk>?>(null);

            if (doc.Nodes.Count > 0 && proposedNodes is not null)
            {
                var ids = doc.Nodes.Select(node => node.Id).ToHashSet();
                var nextOrder = doc.Nodes.Max(node => node.OrderIndex) + 1;
                doc.Nodes.AddRange(proposedNodes.Where(node => ids.Add(node.Id))
                    .Select(node => node with { OrderIndex = nextOrder++ }));
            }
            var allowedNodes = doc.Nodes.Select(node => node.Id).ToHashSet();
            var ordered = doc.Chunks.OrderBy(c => c.ChunkIndex).ToList();
            var firstOldIdx = ordered.FindIndex(c => c.PageNumber == pageNumber && c.IsOcr);
            var insertAt = firstOldIdx >= 0
                ? firstOldIdx
                : ordered.Count(c => (c.PageNumber ?? int.MaxValue) <= pageNumber);

            var changedNodes = ordered.Where(c => c.PageNumber == pageNumber && c.IsOcr).Select(c => c.NodeId).ToArray();
            ordered.RemoveAll(c => c.PageNumber == pageNumber && c.IsOcr);
            var inserted = newPageChunks.Select(c => new DocumentChunk
            {
                Id = c.Id,
                DocumentId = documentId,
                ChunkIndex = c.ChunkIndex,
                NodeId = c.NodeId is Guid id && allowedNodes.Contains(id) ? id : null,
                Content = c.Content,
                SectionTitle = c.SectionTitle,
                PageNumber = pageNumber,
                SourceMetaJson = c.SourceMetaJson,
                TokenEstimate = c.TokenEstimate,
                IsOcr = c.IsOcr,
                OcrConfidence = c.OcrConfidence,
                NeedsReview = c.NeedsReview,
                Embedding = c.Embedding
            }).ToList();

            var insertIndex = Math.Clamp(insertAt, 0, ordered.Count);
            ordered.InsertRange(insertIndex, inserted);

            var reindexed = new List<DocumentChunk>(ordered.Count);
            for (var i = 0; i < ordered.Count; i++)
            {
                var c = ordered[i];
                reindexed.Add(new DocumentChunk
                {
                    Id = c.Id,
                    DocumentId = c.DocumentId,
                    ChunkIndex = i,
                    NodeId = c.NodeId,
                    Content = c.Content,
                    SectionTitle = c.SectionTitle,
                    PageNumber = c.PageNumber,
                    SourceMetaJson = c.SourceMetaJson,
                    TokenEstimate = c.TokenEstimate,
                    IsOcr = c.IsOcr,
                    OcrConfidence = c.OcrConfidence,
                    NeedsReview = c.NeedsReview,
                    Embedding = c.Embedding,
                    Document = c.Document
                });
            }

            doc.Chunks.Clear();
            doc.Chunks.AddRange(reindexed);
            doc.ChunkCount = doc.Chunks.Count;
            InvalidateSummaries(doc, changedNodes.Concat(inserted.Select(chunk => chunk.NodeId)));

            var returnedInserted = reindexed.Skip(insertIndex).Take(inserted.Count).ToList();
            return Task.FromResult<IReadOnlyList<DocumentChunk>?>(returnedInserted);
        }
    }

    Task<OcrCacheEntry?> IOcrCacheStore.GetAsync(Guid tenantId, string imageHash, string provider, string model, CancellationToken ct)
    {
        var key = $"{tenantId:N}|{imageHash}|{provider}|{model}";
        return Task.FromResult(state.OcrCache.TryGetValue(key, out var entry) ? entry : null);
    }

    Task IOcrCacheStore.SetAsync(OcrCacheEntry entry, CancellationToken ct)
    {
        if (entry.TenantId == Guid.Empty) entry.TenantId = CurrentTenantId;
        var key = $"{entry.TenantId:N}|{entry.ImageHash}|{entry.Provider}|{entry.Model}";
        state.OcrCache[key] = entry;
        return Task.CompletedTask;
    }

    public Task SaveJobAsync(IngestionJob job, CancellationToken ct = default)
    {
        if (job.TenantId == Guid.Empty) job.TenantId = CurrentTenantId;
        _jobs[job.Id] = job;
        return Task.CompletedTask;
    }

    public Task<IngestionJob?> GetJobAsync(Guid jobId, CancellationToken ct = default)
        => Task.FromResult(_jobs.TryGetValue(jobId, out var job) && job.TenantId == CurrentTenantId ? job : null);

    public Task<IReadOnlyList<IngestionJob>> ListPendingJobsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<IngestionJob>>(
            _jobs.Values
                .Where(j => j.Status is IngestionJobStatus.Queued or IngestionJobStatus.Processing)
                .OrderBy(j => j.CreatedAtUtc)
                .ToList());

    public Task SaveAccountAsync(ProvisionedAccount account, CancellationToken ct = default)
    {
        _accounts[account.Id] = account;
        return Task.CompletedTask;
    }

    public Task<ProvisionedAccount?> GetAccountByIdAsync(Guid accountId, CancellationToken ct = default)
        => Task.FromResult(_accounts.GetValueOrDefault(accountId));

    public Task<ProvisionedAccount?> GetAccountByTokenHashAsync(string tokenHash, CancellationToken ct = default)
        => Task.FromResult(_accounts.Values.FirstOrDefault(a => a.InviteTokenHash == tokenHash));

    public Task<IReadOnlyList<ProvisionedAccount>> ListAccountsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ProvisionedAccount>>(
            _accounts.Values.OrderByDescending(a => a.CreatedAtUtc).ToList());

    public Task<QuotaCheckResult> TryConsumeAccountRequestAsync(Guid accountId, CancellationToken ct = default)
    {
        lock (_quotaLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (!_accounts.TryGetValue(accountId, out var acct) || acct.IsRevoked)
                return Task.FromResult(new QuotaCheckResult(false, "account_revoked"));

            if (acct.ExpiresAtUtc <= now)
                return Task.FromResult(new QuotaCheckResult(false, "account_expired", ExpiresAtUtc: acct.ExpiresAtUtc));

            if (acct.QuotaResetAtUtc <= now)
            {
                acct.RequestsUsedToday = 0;
                acct.QuotaResetAtUtc = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
            }

            if (acct.RequestsUsedToday >= acct.MaxRequestsPerDay)
                return Task.FromResult(new QuotaCheckResult(false, "quota_exceeded", 0, acct.MaxRequestsPerDay, acct.QuotaResetAtUtc, acct.ExpiresAtUtc));

            acct.RequestsUsedToday += 1;
            return Task.FromResult(new QuotaCheckResult(
                true,
                RemainingToday: Math.Max(0, acct.MaxRequestsPerDay - acct.RequestsUsedToday),
                MaxRequestsPerDay: acct.MaxRequestsPerDay,
                ResetAtUtc: acct.QuotaResetAtUtc,
                ExpiresAtUtc: acct.ExpiresAtUtc));
        }
    }

    public Task<IReadOnlyList<StudioArtifact>> ListArtifactsAsync(Guid notebookId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StudioArtifact>>(
            _artifacts.Values.Where(a => a.TenantId == CurrentTenantId && a.NotebookId == notebookId)
                .OrderByDescending(a => a.CreatedAtUtc).ToList());

    public Task SaveArtifactAsync(StudioArtifact artifact, CancellationToken ct = default)
    {
        if (artifact.TenantId == Guid.Empty) artifact.TenantId = CurrentTenantId;
        _artifacts[artifact.Id] = artifact;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Note>> ListNotesAsync(Guid notebookId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Note>>(
            _notes.Values.Where(n => n.TenantId == CurrentTenantId && n.NotebookId == notebookId)
                .OrderByDescending(n => n.CreatedAtUtc).ToList());

    public Task<Note?> GetNoteAsync(Guid noteId, CancellationToken ct = default)
        => Task.FromResult(_notes.TryGetValue(noteId, out var note) && note.TenantId == CurrentTenantId ? note : null);

    public Task SaveNoteAsync(Note note, CancellationToken ct = default)
    {
        if (note.TenantId == Guid.Empty) note.TenantId = CurrentTenantId;
        _notes[note.Id] = note;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteNoteAsync(Guid noteId, CancellationToken ct = default)
    {
        if (!_notes.TryGetValue(noteId, out var note) || note.TenantId != CurrentTenantId)
            return Task.FromResult(false);
        return Task.FromResult(_notes.TryRemove(noteId, out _));
    }

    public Task<IReadOnlyList<ChatSession>> ListChatSessionsAsync(Guid notebookId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ChatSession>>(
            state.ChatSessions.Values
                .Where(s => s.TenantId == CurrentTenantId && s.NotebookId == notebookId)
                .OrderByDescending(s => s.UpdatedAtUtc)
                .ToList());

    public Task<ChatSession?> GetChatSessionAsync(Guid sessionId, CancellationToken ct = default)
        => Task.FromResult(state.ChatSessions.TryGetValue(sessionId, out var s) && s.TenantId == CurrentTenantId ? s : null);

    public Task SaveChatSessionAsync(ChatSession session, CancellationToken ct = default)
    {
        if (session.TenantId == Guid.Empty) session.TenantId = CurrentTenantId;
        state.ChatSessions[session.Id] = session;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteChatSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        if (!state.ChatSessions.TryGetValue(sessionId, out var s) || s.TenantId != CurrentTenantId)
            return Task.FromResult(false);
        var removed = state.ChatSessions.TryRemove(sessionId, out _);
        if (removed)
        {
            foreach (var msgId in state.ChatMessages.Values.Where(m => m.SessionId == sessionId).Select(m => m.Id).ToList())
                state.ChatMessages.TryRemove(msgId, out _);
        }
        return Task.FromResult(removed);
    }

    public Task<IReadOnlyList<StoredChatMessage>> ListChatMessagesAsync(Guid sessionId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StoredChatMessage>>(
            state.ChatMessages.Values
                .Where(m => m.TenantId == CurrentTenantId && m.SessionId == sessionId)
                .OrderBy(m => m.CreatedAtUtc)
                .ToList());

    public Task SaveChatMessageAsync(StoredChatMessage message, CancellationToken ct = default)
    {
        if (message.TenantId == Guid.Empty) message.TenantId = CurrentTenantId;
        state.ChatMessages[message.Id] = message;
        return Task.CompletedTask;
    }

    public Task SaveEvalRunAsync(EvalRun run, CancellationToken ct = default)
    {
        if (run.TenantId == Guid.Empty) run.TenantId = CurrentTenantId;
        state.EvalRuns[run.Id] = run;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<EvalRun>> ListEvalRunsAsync(int limit = 20, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<EvalRun>>(
            state.EvalRuns.Values
                .Where(e => e.TenantId == CurrentTenantId)
                .OrderByDescending(e => e.CreatedAtUtc)
                .Take(limit)
                .ToList());

    public Task<IReadOnlyList<RetrievalResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK,
        Guid? documentIdFilter = null,
        Guid? notebookId = null,
        IReadOnlyList<Guid>? documentIds = null,
        CancellationToken ct = default,
        IReadOnlyList<Guid>? selectedNodeIds = null,
        bool vectorOnly = false)
    {
        lock (state.TreeLock)
        {
            var candidateLimit = Math.Max(topK * 3, 15);
            var scope = new RetrievalScope(notebookId, documentIdFilter, documentIds, selectedNodeIds);
            var allChunks = _documents.Values
                .Where(doc => doc.TenantId == CurrentTenantId && scope.Allows(doc))
                .SelectMany(doc => ScopedChunks(doc, selectedNodeIds).Select(chunk => (Doc: doc, Chunk: chunk)))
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
                    RrfScore: 0,
                    IsOcr: x.Chunk.IsOcr,
                    OcrConfidence: x.Chunk.OcrConfidence,
                    NeedsReview: x.Chunk.NeedsReview,
                    NodeId: x.Chunk.NodeId,
                    SourceMeta: DocumentSourceMeta.Deserialize(x.Chunk.SourceMetaJson)))
                .ToList();

            if (vectorOnly) return Task.FromResult<IReadOnlyList<RetrievalResult>>(vectorResults.Take(topK).ToArray());

            var queryTerms = AccentInsensitiveText.Terms(query).Distinct(StringComparer.Ordinal).ToArray();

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
                    RrfScore: 0,
                    IsOcr: x.Chunk.IsOcr,
                    OcrConfidence: x.Chunk.OcrConfidence,
                    NeedsReview: x.Chunk.NeedsReview,
                    NodeId: x.Chunk.NodeId,
                    SourceMeta: DocumentSourceMeta.Deserialize(x.Chunk.SourceMetaJson)))
                .ToList();

            return Task.FromResult(ReciprocalRankFusion.Fuse(vectorResults, lexicalResults, topK));
        }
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

        var terms = AccentInsensitiveText.Terms(content).CountBy(term => term).ToDictionary();
        var frequency = 0.0;
        foreach (var term in queryTerms)
        {
            if (!terms.TryGetValue(term, out var count)) return 0;
            frequency += count / (count + 1.0);
        }

        return frequency / queryTerms.Length;
    }
}
