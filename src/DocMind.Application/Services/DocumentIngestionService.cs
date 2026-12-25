using System.Security.Cryptography;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed partial class DocumentIngestionService(
    IEnumerable<IDocumentParser> parsers,
    ITextChunker chunker,
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IDocumentStore store,
    ITenantContext tenantContext,
    IngestionQueue queue,
    IOcrService? ocrService = null,
    IOcrPageStorage? pageStorage = null,
    IPageChunkStore? pageChunkStore = null,
    DocumentTreeSummaryService? summaryService = null,
    IObjectStorage? objectStorage = null,
    IDurableIngestionStore? durableStore = null,
    IIngestionLeaseRunner? leaseRunner = null,
    PromptSession? prompts = null,
    EmbeddingPolicy? embeddingPolicy = null,
    ChunkingPolicy? chunkingPolicy = null,
    ISystemSettingsProvider? settingsProvider = null)
{
    public async Task<IngestionOutcome> IngestAsync(
        Stream content,
        string fileName,
        string contentType,
        long fileSizeBytes,
        Guid? notebookId = null,
        CancellationToken ct = default)
    {
        if (objectStorage is not null && durableStore is not null)
        {
            var outcome = await UploadDurablyAsync(content, fileName, contentType, fileSizeBytes, notebookId, null, null, ct);
            if (outcome.Deduplicated && outcome.Document.Status == DocumentStatus.Indexed)
                return new IngestionOutcome(outcome.Document, Deduplicated: true);
            if (outcome.Job is null) throw new InvalidOperationException("The document was not queued for ingestion.");

            var claim = await durableStore.ClaimAsync(DefaultLeaseDuration, outcome.Job.Id, ct);
            if (claim is not null)
            {
                if (leaseRunner is null) await ProcessClaimedJobAsync(claim, null, ct);
                else await leaseRunner.RunAsync(claim, ct);
            }

            var indexed = await WaitForIndexedVersionAsync(outcome.Job.Id, ct);
            return new IngestionOutcome(indexed, outcome.Deduplicated);
        }
        var parser = ResolveParser(fileName, contentType);
        var targetNotebookId = notebookId ?? (await store.EnsureDefaultNotebookAsync(ct)).Id;

        await using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        buffer.Position = 0;

        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(buffer, ct));
        var existing = await store.FindByHashAsync(hash, targetNotebookId, ct);
        if (existing is not null)
        {
            return new IngestionOutcome(existing, Deduplicated: true);
        }

        buffer.Position = 0;
        var documentId = Guid.NewGuid();
        try
        {
            var doc = await BuildIndexedDocumentAsync(
                parser, buffer, fileName, contentType, fileSizeBytes, hash, targetNotebookId, tenantContext.TenantId,
                documentId, tenantContext.AccountId, ct);
            await store.SaveAsync(doc, ct);
            return new IngestionOutcome(doc, Deduplicated: false);
        }
        catch
        {
            if (pageStorage is not null) await pageStorage.DeleteDocumentPagesAsync(documentId, CancellationToken.None);
            throw;
        }
    }

    public async Task<QueuedIngestionOutcome> EnqueueAsync(
        Stream content,
        string fileName,
        string contentType,
        long fileSizeBytes,
        string stagingDirectory,
        Guid? notebookId = null,
        CancellationToken ct = default,
        Guid? replacesDocumentId = null,
        int? maxLogicalDocuments = null)
    {
        if (objectStorage is not null && durableStore is not null)
            return await UploadDurablyAsync(content, fileName, contentType, fileSizeBytes, notebookId,
                replacesDocumentId, maxLogicalDocuments, ct);
        _ = ResolveParser(fileName, contentType);
        var targetNotebookId = notebookId ?? (await store.EnsureDefaultNotebookAsync(ct)).Id;

        Directory.CreateDirectory(stagingDirectory);
        var jobId = Guid.NewGuid();
        var stagingPath = Path.Combine(stagingDirectory, $"{jobId:N}.bin");

        string hash;
        await using (var fs = File.Create(stagingPath))
        {
            await content.CopyToAsync(fs, ct);
            fs.Position = 0;
            hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
        }

        var existing = await store.FindByHashAsync(hash, targetNotebookId, ct);
        if (existing is not null)
        {
            TryDeleteFile(stagingPath);
            return new QueuedIngestionOutcome(existing, null, Deduplicated: true);
        }

        var doc = new KnowledgeDocument
        {
            TenantId = tenantContext.TenantId,
            NotebookId = targetNotebookId,
            FileName = fileName,
            ContentType = contentType,
            ContentHash = hash,
            FileSizeBytes = fileSizeBytes,
            Status = DocumentStatus.Processing,
            IsSelected = true,
            ChunkCount = 0
        };
        await store.SaveAsync(doc, ct);

        var job = new IngestionJob
        {
            Id = jobId,
            TenantId = tenantContext.TenantId,
            NotebookId = targetNotebookId,
            DocumentId = doc.Id,
            AccountId = tenantContext.AccountId,
            FileName = fileName,
            ContentType = contentType,
            FileSizeBytes = fileSizeBytes,
            ContentHash = hash,
            StagingPath = stagingPath,
            Status = IngestionJobStatus.Queued
        };
        await store.SaveJobAsync(job, ct);
        await queue.EnqueueAsync(new QueuedIngestionItem(job.Id, job.TenantId), ct);

        return new QueuedIngestionOutcome(doc, job, Deduplicated: false);
    }

    public async Task ProcessStagedJobAsync(Guid jobId, CancellationToken ct = default)
    {
        if (durableStore is not null)
        {
            throw new InvalidOperationException("Durable jobs must be processed under an ingestion lease.");
        }
        var job = await store.GetJobAsync(jobId, ct);
        if (job is null || job.Status is IngestionJobStatus.Ready or IngestionJobStatus.Failed)
            return;

        job.Status = IngestionJobStatus.Processing;
        job.Attempts += 1;
        await store.SaveJobAsync(job, ct);

        try
        {
            if (!File.Exists(job.StagingPath))
                throw new FileNotFoundException("Staged upload file missing.", job.StagingPath);

            var parser = ResolveParser(job.FileName, job.ContentType);
            await using var fs = File.OpenRead(job.StagingPath);
            var indexed = await BuildIndexedDocumentAsync(
                parser, fs, job.FileName, job.ContentType, job.FileSizeBytes, job.ContentHash,
                job.NotebookId, job.TenantId, job.DocumentId, job.AccountId, ct);

            await store.SaveAsync(indexed, ct);

            job.Status = IngestionJobStatus.Ready;
            job.ErrorMessage = null;
            job.CompletedAtUtc = DateTimeOffset.UtcNow;
            await store.SaveJobAsync(job, ct);
            TryDeleteFile(job.StagingPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            job.Status = IngestionJobStatus.Failed;
            job.ErrorMessage = ex.Message;
            job.CompletedAtUtc = DateTimeOffset.UtcNow;
            await store.SaveJobAsync(job, ct);
            await store.UpdateDocumentStatusAsync(job.DocumentId, DocumentStatus.Failed, 0, ex.Message, ct);
            if (pageStorage is not null) await pageStorage.DeleteDocumentPagesAsync(job.DocumentId, ct);
            TryDeleteFile(job.StagingPath);
        }
    }

    private IDocumentParser ResolveParser(string fileName, string contentType)
        => parsers.FirstOrDefault(p => p.CanParse(fileName, string.Empty))
            ?? parsers.FirstOrDefault(p => p.CanParse(fileName, contentType))
            ?? throw new NotSupportedException(
                $"Unsupported file format: {fileName} ({contentType}).");

    private async Task<KnowledgeDocument> BuildIndexedDocumentAsync(
        IDocumentParser parser,
        Stream stream,
        string fileName,
        string contentType,
        long fileSizeBytes,
        string hash,
        Guid notebookId,
        Guid tenantId,
        Guid documentId,
        Guid? accountId,
        CancellationToken ct,
        Guid? assetAttemptId = null, PdfCheckpoints? checkpoints = null)
    {
        IReadOnlyList<ParsedSegment> segments;
        IReadOnlyList<ParsedSheet> sheets = [];
        using (OcrIngestionScope.Begin(documentId, tenantId, accountId, assetAttemptId, prompts, checkpoints))
        {
            if (parser is ISpreadsheetParser spreadsheet)
            {
                var parsed = await spreadsheet.ParseSpreadsheetAsync(stream, fileName, ct);
                segments = parsed.Segments;
                sheets = parsed.Sheets;
            }
            else
            {
                segments = await parser.ParseAsync(stream, fileName, ct);
                sheets = segments.Select(s => s.Table).OfType<ParsedSheet>().ToArray();
            }
        }
        var doc = new KnowledgeDocument
        {
            Id = documentId,
            TenantId = tenantId,
            NotebookId = notebookId,
            FileName = fileName,
            ContentType = contentType,
            ContentHash = hash,
            FileSizeBytes = fileSizeBytes,
            Status = DocumentStatus.Indexed,
            IsSelected = true,
            TreeRevision = 1,
            SummaryPending = true
        };
        var builder = new DocumentTreeBuilder(doc);
        var drafts = new List<ChunkDraft>();
        var maxChars = chunkingPolicy?.MaxChars ?? 800;
        var overlapChars = chunkingPolicy?.OverlapChars ?? 150;
        for (var segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
        {
            var segment = segments[segmentIndex];
            var nodeId = builder.Add(segment, segmentIndex);
            foreach (var draft in chunker.Chunk([segment], maxChars, overlapChars))
                drafts.Add(draft with { NodeId = nodeId, Index = drafts.Count });
        }
        if (drafts.Count == 0)
            throw new InvalidOperationException($"No extractable text found in '{fileName}'.");

        doc.Nodes.AddRange(builder.Build());
        doc.ChunkCount = drafts.Count;
        var embeddings = await EmbeddingBatchExecutor.GenerateInBatchesAsync(
            embeddingGenerator,
            drafts.Select(d => EmbeddingText(doc.FileName, d)).ToArray(),
            embeddingPolicy,
            ct);

        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id,
                ChunkIndex = draft.Index,
                NodeId = draft.NodeId,
                Content = draft.Content,
                SectionTitle = draft.SectionTitle,
                PageNumber = draft.PageNumber,
                SourceMetaJson = DocumentSourceMeta.Serialize(draft.SourceMeta),
                TokenEstimate = draft.TokenEstimate,
                IsOcr = draft.IsOcr,
                OcrConfidence = draft.OcrConfidence,
                NeedsReview = draft.NeedsReview,
                Embedding = embeddings[i]
            });
        }

        doc.Sheets.AddRange(SpreadsheetProfiles.Create(doc, sheets));

        if (summaryService is not null)
        {
            try
            {
                var summarized = await summaryService.SummarizeAsync(doc.Nodes, doc.Chunks, ct);
                doc.Nodes.Clear();
                doc.Nodes.AddRange(summarized);
                doc.SummaryPending = false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Activity.Current?.AddEvent(new("document.summary.deferred"));
            }
        }
        return doc;
    }

    public async Task<DocumentTreeSnapshot?> BuildReconstructedTreeAsync(
        DocumentTreeSnapshot snapshot, Stream original, CancellationToken ct = default)
    {
        var document = snapshot.Document;
        if (!original.CanSeek)
        {
            await using var spool = CreateScratchFile();
            var storedHash = await SpoolAndHashAsync(original, spool, document.FileSizeBytes, ct);
            if (!storedHash.Equals(document.ContentHash, StringComparison.OrdinalIgnoreCase)) return null;
            return await BuildReconstructedTreeAsync(snapshot, spool, ct);
        }
        var position = original.Position;
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(original, ct));
        if (!hash.Equals(document.ContentHash, StringComparison.OrdinalIgnoreCase)) return null;

        original.Position = position;
        var parser = ResolveParser(document.FileName, document.ContentType);
        IReadOnlyList<ParsedSegment> segments;
        IReadOnlyList<ParsedSheet>? sheets = null;
        using (OcrIngestionScope.Begin(document.Id, document.TenantId, tenantContext.AccountId, prompts: prompts))
        {
            if (parser is ISpreadsheetParser spreadsheet)
            {
                var parsed = await spreadsheet.ParseSpreadsheetAsync(original, document.FileName, ct);
                segments = parsed.Segments;
                sheets = parsed.Sheets;
            }
            else
            {
                segments = await parser.ParseAsync(original, document.FileName, ct);
                if (segments.Any(s => s.Table is not null))
                    sheets = segments.Select(s => s.Table).OfType<ParsedSheet>().ToArray();
            }
        }

        var tree = new DocumentTreeBuilder(document);
        var assignments = new Dictionary<(SourceLocation, string), Queue<(Guid Node, DocumentSourceMeta? Source)>>();
        var byLocation = new Dictionary<(SourceLocation, string?), (Guid Node, DocumentSourceMeta? Source)>();
        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            var node = tree.Add(segment, index);
            var binding = (node, segment.SourceMeta);
            var location = SourceLocation.From(segment.PageNumber, segment.IsOcr, segment.SourceMeta);
            byLocation.TryAdd((location, segment.SectionTitle), binding);
            foreach (var draft in chunker.Chunk([segment], chunkingPolicy?.MaxChars ?? 800, chunkingPolicy?.OverlapChars ?? 150))
            {
                if (!assignments.TryGetValue((location, draft.Content), out var ids))
                {
                    ids = new Queue<(Guid, DocumentSourceMeta?)>();
                    assignments.Add((location, draft.Content), ids);
                }
                ids.Enqueue(binding);
            }
        }
        foreach (var chunk in snapshot.Chunks)
        {
            var location = SourceLocation.From(chunk.PageNumber, chunk.IsOcr,
                DocumentSourceMeta.Deserialize(chunk.SourceMetaJson));
            var binding = assignments.TryGetValue((location, chunk.Content), out var ids) && ids.TryDequeue(out var match)
                ? match
                : byLocation.GetValueOrDefault((location, chunk.SectionTitle), (document.Id, null));
            chunk.NodeId = binding.Node;
            if (binding.Source is not null)
                chunk.SourceMetaJson = DocumentSourceMeta.Serialize(binding.Source);
        }

        return snapshot with
        {
            Nodes = tree.Build(),
            RebuiltSheets = sheets is null ? null : SpreadsheetProfiles.Create(document, sheets, snapshot.Chunks)
        };
    }

    // Repeated text can occur in multiple columns or pages. Asset URLs change
    // between attempts, so compare stable geometry instead of the manifest URL.
    private readonly record struct SourceLocation(int? Page, bool Ocr, string? Region)
    {
        public static SourceLocation From(int? page, bool ocr, DocumentSourceMeta? meta)
            => new(page, ocr, meta?.ExtractionMethod is null ? null :
                DocumentSourceMeta.Serialize(meta with { FigureUrl = null }));
    }

    private string EmbeddingText(string fileName, ChunkDraft draft)
        => embeddingPolicy?.ContextualPrefix == true
            ? new EmbeddingContext(fileName, draft.PageNumber, draft.SectionTitle).Prefix(draft.Content)
            : draft.Content;

    public async Task<DocumentChunk?> ReindexChunkAsync(
        Guid chunkId,
        string updatedContent,
        bool markReviewed,
        CancellationToken ct = default)
    {
        var normalized = TextNormalizer.Normalize(updatedContent);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new InvalidOperationException("Chunk content cannot be empty.");

        var input = normalized;
        if (embeddingPolicy?.ContextualPrefix == true)
        {
            var context = await store.GetEmbeddingContextAsync(chunkId, ct);
            if (context is null) return null;
            input = context.Prefix(normalized);
        }
        var embedding = await EmbeddingBatchExecutor.GenerateSingleAsync(embeddingGenerator, input, embeddingPolicy, ct);
        var tokenEstimate = Math.Max(1, (int)Math.Ceiling(normalized.Length / 4.0));
        return await store.UpdateChunkAsync(chunkId, normalized, embedding, tokenEstimate, !markReviewed, ct);
    }

    public async Task<ReOcrPageResult?> ReOcrPageAsync(
        Guid documentId,
        int pageNumber,
        CancellationToken ct = default)
    {
        if (ocrService is null || pageStorage is null || pageChunkStore is null)
            throw new InvalidOperationException("Per-page Re-OCR services are not configured.");

        var doc = await store.GetAsync(documentId, ct);
        if (doc is null) return null;

        var images = await pageStorage.GetPageImagesAsync(documentId, pageNumber, ct);
        if (images.Count == 0) return null;

        IReadOnlyList<OcrResult> results;
        using (OcrIngestionScope.Begin(documentId, tenantContext.TenantId, tenantContext.AccountId, prompts: prompts))
        {
            results = await OcrPageProcessor.ExtractAsync(
                ocrService, images, pageNumber, $"{doc.FileName} Page {pageNumber}", ct, bypassCache: true);
        }

        var needsReviewThreshold = settingsProvider is not null
            ? (await settingsProvider.GetCurrentAsync(ct)).NeedsReviewThreshold
            : 0.75;
        var segments = results.Select((result, i) => OcrPageProcessor.ToSegment(result, images[i], pageNumber, needsReviewThreshold))
            .OfType<ParsedSegment>().ToArray();
        if (segments.Length == 0)
            throw new InvalidOperationException($"Re-OCR produced empty text for '{doc.FileName}' page {pageNumber}.");

        if (segments.Any(s => s.SourceMeta is { ExtractionMethod: DocumentTextPostProcessor.LayoutOcr, Bbox: not null }))
        {
            var existing = await store.ListChunksByDocumentAsync(documentId, ct);
            var native = existing.Where(c => c.PageNumber == pageNumber && !c.IsOcr)
                .Select(c => new ParsedSegment(c.Content, pageNumber, c.SectionTitle,
                    SourceMeta: DocumentSourceMeta.Deserialize(c.SourceMetaJson))).ToArray();
            segments = segments.Where(s => !DocumentTextPostProcessor.DuplicatesNative(s, native)).ToArray();
            if (segments.Length == 0)
                throw new InvalidOperationException("Re-OCR duplicated existing native text. The indexed page was preserved.");
        }

        var minConfidence = segments.Min(segment => segment.OcrConfidence ?? 0);
        var needsReview = segments.Any(segment => segment.NeedsReview);
        var tree = new DocumentTreeBuilder(doc);
        var drafts = new List<ChunkDraft>();
        var maxChars = chunkingPolicy?.MaxChars ?? 800;
        var overlapChars = chunkingPolicy?.OverlapChars ?? 150;
        for (var index = 0; index < segments.Length; index++)
        {
            var nodeId = tree.Add(segments[index], index);
            foreach (var draft in chunker.Chunk([segments[index]], maxChars, overlapChars))
                drafts.Add(draft with { NodeId = nodeId, Index = drafts.Count });
        }
        if (drafts.Count == 0)
            throw new InvalidOperationException($"No chunks generated after Re-OCR for page {pageNumber}.");

        var embeddings = await EmbeddingBatchExecutor.GenerateInBatchesAsync(
            embeddingGenerator,
            drafts.Select(d => EmbeddingText(doc.FileName, d)).ToArray(),
            embeddingPolicy,
            ct);

        var newChunks = new List<DocumentChunk>(drafts.Count);
        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            newChunks.Add(new DocumentChunk
            {
                DocumentId = documentId,
                ChunkIndex = draft.Index,
                NodeId = draft.NodeId,
                Content = draft.Content,
                SectionTitle = draft.SectionTitle,
                PageNumber = pageNumber,
                TokenEstimate = draft.TokenEstimate,
                IsOcr = true,
                OcrConfidence = draft.OcrConfidence,
                NeedsReview = draft.NeedsReview,
                SourceMetaJson = DocumentSourceMeta.Serialize(draft.SourceMeta),
                Embedding = embeddings[i]
            });
        }

        var replaced = await pageChunkStore.ReplacePageChunksAsync(documentId, pageNumber, newChunks, ct, tree.Build());
        if (replaced is null) return null;

        return new ReOcrPageResult(documentId, pageNumber, minConfidence, needsReview, replaced);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort staging cleanup
        }
    }
}

public sealed record IngestionOutcome(KnowledgeDocument Document, bool Deduplicated);
public sealed record QueuedIngestionOutcome(KnowledgeDocument Document, IngestionJob? Job, bool Deduplicated);
