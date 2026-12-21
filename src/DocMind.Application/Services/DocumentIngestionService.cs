using System.Security.Cryptography;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed class DocumentIngestionService(
    IEnumerable<IDocumentParser> parsers,
    ITextChunker chunker,
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IDocumentStore store,
    ITenantContext tenantContext,
    IngestionQueue queue,
    IOcrService? ocrService = null,
    IOcrPageStorage? pageStorage = null,
    IPageChunkStore? pageChunkStore = null)
{
    public async Task<IngestionOutcome> IngestAsync(
        Stream content,
        string fileName,
        string contentType,
        long fileSizeBytes,
        Guid? notebookId = null,
        CancellationToken ct = default)
    {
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
        CancellationToken ct = default)
    {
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
        CancellationToken ct)
    {
        IReadOnlyList<ParsedSegment> segments;
        using (OcrIngestionScope.Begin(documentId, tenantId, accountId))
        {
            segments = await parser.ParseAsync(stream, fileName, ct);
        }
        var drafts = chunker.Chunk(segments);

        if (drafts.Count == 0)
            throw new InvalidOperationException($"No extractable text found in '{fileName}'.");

        var embeddings = await embeddingGenerator.GenerateAsync(
            drafts.Select(d => d.Content),
            cancellationToken: ct);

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
            ChunkCount = drafts.Count
        };

        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id,
                ChunkIndex = draft.Index,
                Content = draft.Content,
                SectionTitle = draft.SectionTitle,
                PageNumber = draft.PageNumber,
                SourceMetaJson = DocumentSourceMeta.Serialize(draft.SourceMeta),
                TokenEstimate = draft.TokenEstimate,
                IsOcr = draft.IsOcr,
                OcrConfidence = draft.OcrConfidence,
                NeedsReview = draft.NeedsReview,
                Embedding = embeddings[i].Vector.ToArray()
            });
        }

        return doc;
    }

    public async Task<DocumentChunk?> ReindexChunkAsync(
        Guid chunkId,
        string updatedContent,
        bool markReviewed,
        CancellationToken ct = default)
    {
        var normalized = TextNormalizer.Normalize(updatedContent);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new InvalidOperationException("Chunk content cannot be empty.");

        var embedding = await embeddingGenerator.GenerateVectorAsync(normalized, cancellationToken: ct);
        var tokenEstimate = Math.Max(1, (int)Math.Ceiling(normalized.Length / 4.0));
        return await store.UpdateChunkAsync(chunkId, normalized, embedding.ToArray(), tokenEstimate, !markReviewed, ct);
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
        using (OcrIngestionScope.Begin(documentId, tenantContext.TenantId, tenantContext.AccountId))
        {
            results = await OcrPageProcessor.ExtractAsync(
                ocrService, images, pageNumber, $"{doc.FileName} Page {pageNumber}", ct, bypassCache: true);
        }

        var segments = results.Select((result, i) => OcrPageProcessor.ToSegment(result, images[i], pageNumber))
            .OfType<ParsedSegment>().ToArray();
        if (segments.Length == 0)
            throw new InvalidOperationException($"Re-OCR produced empty text for '{doc.FileName}' page {pageNumber}.");

        var minConfidence = segments.Min(segment => segment.OcrConfidence ?? 0);
        var needsReview = segments.Any(segment => segment.NeedsReview);
        var drafts = chunker.Chunk(segments);
        if (drafts.Count == 0)
            throw new InvalidOperationException($"No chunks generated after Re-OCR for page {pageNumber}.");

        var embeddings = await embeddingGenerator.GenerateAsync(
            drafts.Select(d => d.Content),
            cancellationToken: ct);

        var newChunks = new List<DocumentChunk>(drafts.Count);
        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            newChunks.Add(new DocumentChunk
            {
                DocumentId = documentId,
                ChunkIndex = draft.Index,
                Content = draft.Content,
                SectionTitle = draft.SectionTitle,
                PageNumber = pageNumber,
                TokenEstimate = draft.TokenEstimate,
                IsOcr = true,
                OcrConfidence = draft.OcrConfidence,
                NeedsReview = draft.NeedsReview,
                SourceMetaJson = DocumentSourceMeta.Serialize(draft.SourceMeta),
                Embedding = embeddings[i].Vector.ToArray()
            });
        }

        var replaced = await pageChunkStore.ReplacePageChunksAsync(documentId, pageNumber, newChunks, ct);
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
