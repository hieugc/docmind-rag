using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class InMemoryDocumentStore
{
    public Task<DocumentTreeSnapshot?> GetTreeAsync(Guid documentId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (state.TreeLock)
        {
            if (!_documents.TryGetValue(documentId, out var doc) || doc.TenantId != CurrentTenantId)
                return Task.FromResult<DocumentTreeSnapshot?>(null);
            var snapshot = CloneTreeDocument(doc);
            return Task.FromResult<DocumentTreeSnapshot?>(new(snapshot, snapshot.Nodes, snapshot.Chunks));
        }
    }

    public Task<bool> ReplaceTreeAsync(DocumentTreeSnapshot snapshot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (state.TreeLock)
        {
            if (!_documents.TryGetValue(snapshot.Document.Id, out var doc) || doc.TenantId != CurrentTenantId
                || doc.TreeRevision != snapshot.Document.TreeRevision)
            {
                return Task.FromResult(false);
            }

            var copy = CloneTreeDocument(doc);
            var nodes = snapshot.Nodes.ToDictionary(node => node.Id);
            foreach (var node in nodes.Values)
            {
                if (node.DocumentId != doc.Id || node.TenantId != doc.TenantId || node.NotebookId != doc.NotebookId
                    || (node.ParentId is Guid parent && !nodes.ContainsKey(parent)))
                    throw new InvalidOperationException("The document tree contains an out-of-scope node.");
            }

            var assignments = snapshot.Chunks.ToDictionary(chunk => chunk.Id);
            foreach (var chunk in copy.Chunks)
            {
                if (!assignments.TryGetValue(chunk.Id, out var assignment)) continue;
                chunk.NodeId = assignment.NodeId;
                chunk.SourceMetaJson = assignment.SourceMetaJson;
                if (chunk.NodeId is Guid node && !nodes.ContainsKey(node))
                    throw new InvalidOperationException("The document tree contains an invalid chunk assignment.");
            }

            copy.Nodes.Clear();
            copy.Nodes.AddRange(snapshot.Nodes);
            if (snapshot.RebuiltSheets is not null)
            {
                copy.Sheets.Clear();
                copy.Sheets.AddRange(snapshot.RebuiltSheets);
            }
            copy.TreeRevision++;
            copy.SummaryPending = true;
            _documents[doc.Id] = copy;
            return Task.FromResult(true);
        }
    }

    public Task<bool> PublishSummariesAsync(Guid documentId, long revision, IReadOnlyList<DocumentNode> nodes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (state.TreeLock)
        {
            if (!_documents.TryGetValue(documentId, out var doc) || doc.TenantId != CurrentTenantId
                || doc.TreeRevision != revision || !doc.SummaryPending)
            {
                return Task.FromResult(false);
            }

            var copy = CloneTreeDocument(doc);
            var summaries = nodes.ToDictionary(node => node.Id);
            for (var i = 0; i < copy.Nodes.Count; i++)
            {
                var node = copy.Nodes[i];
                var summary = summaries[node.Id];
                copy.Nodes[i] = node with { SummaryText = summary.SummaryText, SummaryEmbedding = summary.SummaryEmbedding };
            }
            copy.SummaryPending = false;
            _documents[doc.Id] = copy;
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<PendingDocumentTree>> ListPendingSummariesAsync(CancellationToken ct = default)
    {
        lock (state.TreeLock)
        {
            return Task.FromResult<IReadOnlyList<PendingDocumentTree>>(_documents.Values
                .Where(doc => doc.SummaryPending && doc.Status == DocumentStatus.Indexed)
                .OrderBy(doc => doc.CreatedAtUtc).Take(32)
                .Select(doc => new PendingDocumentTree(doc.TenantId, doc.Id)).ToArray());
        }
    }

    public Task<bool> IsValidSelectionAsync(RetrievalScope scope, CancellationToken ct = default)
    {
        if (scope.NodeIds is not { Count: > 0 } requested) return Task.FromResult(true);
        lock (state.TreeLock)
        {
            var valid = _documents.Values.Where(doc => doc.TenantId == CurrentTenantId && scope.Allows(doc))
                .SelectMany(doc => doc.Nodes.Count == 0 ? [doc.Id] : doc.Nodes.Select(node => node.Id))
                .ToHashSet();
            return Task.FromResult(requested.All(valid.Contains));
        }
    }

    public Task<IReadOnlyList<RetrievalResult>> ExpandContextAsync(
        IReadOnlyList<RetrievalResult> hits, RetrievalScope scope, int evidenceLimit, CancellationToken ct = default)
    {
        lock (state.TreeLock)
        {
            var hitDocuments = hits.Select(hit => hit.DocumentId).ToHashSet();
            var documents = _documents.Values
                .Where(doc => hitDocuments.Contains(doc.Id) && doc.TenantId == CurrentTenantId && scope.Allows(doc)).ToArray();
            var nodes = documents.SelectMany(doc => doc.Nodes).ToArray();
            var candidates = documents.SelectMany(doc => ScopedChunks(doc, scope.NodeIds)
                .Select(chunk => DocumentTreeContext.AsEvidence(doc, chunk))).ToArray();
            var visibleHits = hits.Where(hit => documents.Any(doc => doc.Id == hit.DocumentId)).ToArray();
            return Task.FromResult(DocumentTreeContext.Expand(visibleHits, nodes, candidates, evidenceLimit));
        }
    }

    public Task<IReadOnlyList<RetrievalResult>> SearchSummariesAsync(
        float[] queryEmbedding, RetrievalScope scope, int topK, CancellationToken ct = default)
    {
        lock (state.TreeLock)
        {
            var scored = _documents.Values.Where(doc => doc.TenantId == CurrentTenantId && scope.Allows(doc))
                .SelectMany(doc => doc.Nodes.Where(node => node.SummaryEmbedding is not null && node.SummaryText is not null
                    && node.NodeType is DocumentNodeType.Document or DocumentNodeType.Chapter
                    && NodeInScope(doc, node, scope.NodeIds))
                    .Select(node => (Doc: doc, Node: node, Score: CosineSimilarity(queryEmbedding, node.SummaryEmbedding!))))
                .OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Node.Id).Take(topK * 4).ToArray();

            var results = new List<RetrievalResult>();
            foreach (var hit in scored.DistinctBy(hit => hit.Doc.Id).Concat(scored).DistinctBy(hit => hit.Node.Id).Take(topK))
            {
                var descendants = hit.Doc.Nodes.Where(node => DocumentTreeContext.IsWithin(node.Path, hit.Node.Path))
                    .Select(node => node.Id).ToHashSet();
                var proof = ScopedChunks(hit.Doc, scope.NodeIds).OrderBy(chunk => chunk.ChunkIndex)
                    .FirstOrDefault(chunk => chunk.NodeId is Guid id && descendants.Contains(id));
                if (proof is not null)
                {
                    results.Add(DocumentTreeContext.AsEvidence(hit.Doc, proof, Math.Max(0, hit.Score))
                        with { ContextExcerpt = hit.Node.SummaryText });
                }
            }
            return Task.FromResult<IReadOnlyList<RetrievalResult>>(results.DistinctBy(hit => hit.ChunkId).ToArray());
        }
    }

    private static bool NodeInScope(KnowledgeDocument doc, DocumentNode node, IReadOnlyList<Guid>? selected)
        => selected is null || doc.Nodes.Any(parent => selected.Contains(parent.Id)
            && DocumentTreeContext.IsWithin(node.Path, parent.Path));

    private static IEnumerable<DocumentChunk> ScopedChunks(KnowledgeDocument document, IReadOnlyList<Guid>? selected)
    {
        if (selected is null) return document.Chunks;
        if (document.Nodes.Count == 0) return selected.Contains(document.Id) ? document.Chunks : [];
        var matchedNodes = document.Nodes.Where(node => NodeInScope(document, node, selected))
            .Select(node => node.Id).ToHashSet();
        return document.Chunks.Where(chunk => chunk.NodeId is Guid node && matchedNodes.Contains(node));
    }

    private static void InvalidateSummaries(KnowledgeDocument doc, IEnumerable<Guid?> changedNodes)
    {
        var affected = DocumentTreeContext.AncestorIds(doc.Nodes, changedNodes);
        if (affected.Count == 0) return;
        for (var i = 0; i < doc.Nodes.Count; i++)
        {
            if (affected.Contains(doc.Nodes[i].Id))
                doc.Nodes[i] = doc.Nodes[i] with { SummaryText = null, SummaryEmbedding = null };
        }
        doc.TreeRevision++;
        doc.SummaryPending = true;
    }

    private static KnowledgeDocument CloneTreeDocument(KnowledgeDocument doc) => new()
    {
        Id = doc.Id,
        TenantId = doc.TenantId,
        NotebookId = doc.NotebookId,
        FileName = doc.FileName,
        ContentType = doc.ContentType,
        ContentHash = doc.ContentHash,
        FileSizeBytes = doc.FileSizeBytes,
        Status = doc.Status,
        IsSelected = doc.IsSelected,
        ChunkCount = doc.ChunkCount,
        ErrorMessage = doc.ErrorMessage,
        CreatedAtUtc = doc.CreatedAtUtc,
        TreeRevision = doc.TreeRevision,
        LogicalDocKey = doc.LogicalDocKey,
        Version = doc.Version,
        IsActive = doc.IsActive,
        ReplacesDocumentId = doc.ReplacesDocumentId,
        OriginalObjectKey = doc.OriginalObjectKey,
        AssetAttemptId = doc.AssetAttemptId,
        SummaryPending = doc.SummaryPending,
        Nodes = [.. doc.Nodes],
        Sheets = [.. doc.Sheets],
        Chunks = doc.Chunks.Select(chunk => new DocumentChunk
        {
            Id = chunk.Id,
            DocumentId = chunk.DocumentId,
            ChunkIndex = chunk.ChunkIndex,
            NodeId = chunk.NodeId,
            Content = chunk.Content,
            SectionTitle = chunk.SectionTitle,
            PageNumber = chunk.PageNumber,
            SourceMetaJson = chunk.SourceMetaJson,
            TokenEstimate = chunk.TokenEstimate,
            IsOcr = chunk.IsOcr,
            OcrConfidence = chunk.OcrConfidence,
            NeedsReview = chunk.NeedsReview,
            Embedding = chunk.Embedding
        }).ToList()
    };
}
