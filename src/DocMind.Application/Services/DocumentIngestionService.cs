using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace DocMind.Application.Services;

public sealed record UploadSizeBudget(long MaxBytes);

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
    ISystemSettingsProvider? settingsProvider = null,
    IPdfStageStore? stageStore = null,
    ILogger<DocumentIngestionService>? logger = null,
    IOcrPageDiagnosticsStore? diagnosticsStore = null,
    IEmbeddingTargetResolver? embeddingTargetResolver = null,
    IDocumentTreeStore? treeStore = null,
    UploadSizeBudget? uploadSizeBudget = null,
    ITenantPolicyStore? tenantPolicyStore = null)
{
    public async Task<IngestionOutcome> IngestAsync(
        Stream content,
        string fileName,
        string contentType,
        long fileSizeBytes,
        Guid? notebookId = null,
        CancellationToken ct = default,
        int? maxLogicalDocuments = null,
        string? logicalDocKeyOverride = null)
    {
        if (objectStorage is not null && durableStore is not null)
        {
            var outcome = await UploadDurablyAsync(content, fileName, contentType, fileSizeBytes, notebookId, null, maxLogicalDocuments, ct,
                logicalDocKeyOverride: logicalDocKeyOverride);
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

        var tempFile = Path.Combine(Path.GetTempPath(), $"docmind-ingest-{Guid.NewGuid():N}.bin");
        try
        {
            string hash;
            await using (var fs = new FileStream(tempFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                             81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await content.CopyToAsync(fs, ct);
                fs.Position = 0;
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
            }

            var existing = await store.FindByHashAsync(hash, targetNotebookId, ct);
            if (existing is not null)
            {
                return new IngestionOutcome(existing, Deduplicated: true);
            }

            var documentId = Guid.NewGuid();
            try
            {
                await using var readStream = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.Read,
                    81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var doc = await BuildIndexedDocumentAsync(
                    parser, readStream, fileName, contentType, fileSizeBytes, hash, targetNotebookId, tenantContext.TenantId,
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
        finally
        {
            TryDeleteFile(tempFile);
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
        Guid? assetAttemptId = null,
        string? cacheOwnerKey = null,
        PdfCheckpoints? checkpoints = null,
        PdfStageRunContext? stageContext = null)
    {
        IReadOnlyList<ParsedSegment> segments = [];
        IReadOnlyList<ParsedSheet> sheets = [];
        PageProgress? stage3FinalProgress = null;
        var resolvedCacheOwnerKey = string.IsNullOrWhiteSpace(cacheOwnerKey)
            ? (tenantContext is IAccessContext ac ? ac.OwnerUserId : AccessOwnership.NormalizeOwner(tenantContext.AccountId?.ToString("D")))
            : cacheOwnerKey;
        using var ocrScope = OcrIngestionScope.Begin(documentId, tenantId, accountId, assetAttemptId, prompts, checkpoints,
            stageContext, resolvedCacheOwnerKey, hash);
        var reusedStage3 = false;
        if (stageContext?.StageStore is { } activeStore
            && parser is IStageAwarePdfParser stageParser
            && stageContext.StartStage is IngestionStage.Auto or IngestionStage.Embed)
        {
            var expectedStage3Hash = await stageParser.ComputeStage3ConfigHashAsync(prompts, ct);
            var manifest = await activeStore.TryGetStage3ManifestAsync(
                tenantId, hash, expectedStage3Hash,
                allowLatestFallback: stageContext.StartStage == IngestionStage.Embed, ct);
            if (manifest is not null)
            {
                reusedStage3 = true;
                if (manifest.OriginalPageCount is int orig && manifest.IndexedPageCount is int indexedCount)
                    OcrIngestionScope.RecordPageBounds(orig, indexedCount);
                stageContext.ResolvedStage3ConfigHash = manifest.Stage3ConfigHash;
                stageContext.Tracker.InitializeTotalPages(manifest.TotalPages);
                stageContext.Tracker.MarkStageSkippedReady(IngestionStage.Render, manifest.TotalPages, manifest.TotalPages);
                stageContext.Tracker.MarkStageSkippedReady(IngestionStage.Layout, manifest.TotalPages, manifest.TotalPages);
                stageContext.Tracker.MarkStageSkippedReady(IngestionStage.Ocr, manifest.TotalPages, manifest.TotalPages);
                stage3FinalProgress = BuildStage3SummaryProgress(manifest);
                segments = await stageParser.HydrateReusedStage3Async(activeStore, tenantId, documentId, hash, manifest, ct);
                await stageContext.ReportAsync(stage3FinalProgress, ct);
            }
        }

        if (!reusedStage3)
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
        var (originalPageCount, indexedPageCount) = OcrIngestionScope.GetPageBounds();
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
            OriginalPageCount = originalPageCount,
            IndexedPageCount = indexedPageCount,
            TreeRevision = 1,
            SummaryPending = true
        };
        var builder = new DocumentTreeBuilder(doc);
        var maxChars = chunkingPolicy?.MaxChars ?? 800;
        var overlapChars = chunkingPolicy?.OverlapChars ?? 150;
        segments = ConsolidateSegmentsForChunking(segments, maxChars);
        if (parser is not ISpreadsheetParser)
        {
            var extractedTables = OcrTableSheetExtractor.ExtractAndBind(segments);
            segments = extractedTables.Segments;
            if (extractedTables.Sheets.Count > 0)
                sheets = sheets.Count == 0 ? extractedTables.Sheets : [.. sheets, .. extractedTables.Sheets];
        }
        var (chunkingStrategy, adaptiveSegments) = AdaptiveStructureChunker.Prepare(fileName, segments, maxChars);
        var drafts = CreateChunkDrafts(adaptiveSegments, builder, maxChars, overlapChars);
        if (drafts.Count == 0)
            throw new InvalidOperationException($"No extractable text found in '{fileName}'.");

        var isOcrDocument = drafts.Any(d => d.IsOcr) || segments.Any(s => s.IsOcr);
        var pipelineMode = segments.Any(s => string.Equals(s.SourceMeta?.ExtractionMethod, "fullpage_v2", StringComparison.OrdinalIgnoreCase))
            ? "fullpage_v2"
            : isOcrDocument ? "layout_v1" : "native";
        var needsReviewPages = drafts
            .Where(d => d.NeedsReview)
            .Select(d => d.PageNumber ?? 1)
            .Distinct()
            .Order()
            .ToArray();
        var tenantPolicy = tenantPolicyStore is not null ? await tenantPolicyStore.GetTenantAsync(tenantId, ct) : null;
        var lowQualityAction = tenantPolicy?.LowOcrQualityAction ?? LowOcrQualityAction.ServeWithWarning;
        doc.OcrPipelineMode = pipelineMode;
        doc.NeedsReviewPageCount = needsReviewPages.Length;
        doc.OcrQualityStatus = !isOcrDocument
            ? OcrQualityStatus.NotApplicable
            : needsReviewPages.Length == 0
                ? OcrQualityStatus.Verified
                : lowQualityAction == LowOcrQualityAction.RejectRequestReupload
                    ? OcrQualityStatus.Rejected
                    : OcrQualityStatus.NeedsReview;
        if (needsReviewPages.Length > 0)
            doc.OcrQualityIssuesJson = JsonSerializer.Serialize(new { reviewPages = needsReviewPages, pipelineMode });

        var builtNodes = builder.Build();
        if (builtNodes.Count > 0 && builtNodes[0].NodeType == DocumentNodeType.Document)
        {
            doc.Nodes.Add(AdaptiveStructureChunker.StampRootNodeMeta(builtNodes[0], chunkingStrategy));
            for (var n = 1; n < builtNodes.Count; n++) doc.Nodes.Add(builtNodes[n]);
        }
        else
        {
            doc.Nodes.AddRange(builtNodes);
        }
        doc.ChunkCount = drafts.Count;

        // Lock one concrete embedding model + signature + batch policy for the entire job so
        // mid-job settings updates cannot mix vector spaces across summaries and chunk batches.
        var pinnedEmbedding = embeddingTargetResolver is not null
            ? await embeddingTargetResolver.PinAsync(ct)
            : null;
        var activeEmbeddingGenerator = pinnedEmbedding?.Generator ?? embeddingGenerator;
        var activeEmbeddingPolicy = pinnedEmbedding?.Policy ?? embeddingPolicy;

        if (summaryService is not null)
        {
            try
            {
                var summaryDrafts = drafts.Select(draft => new DocumentChunk
                {
                    DocumentId = doc.Id,
                    ChunkIndex = draft.Index,
                    NodeId = draft.NodeId,
                    Content = draft.Content
                }).ToArray();
                var deferChildSummaries = doc.Nodes.Count(DocumentTreeSummaryService.IsDeferredSummaryNode) > 6;
                var summarized = deferChildSummaries
                    ? await summaryService.SummarizeRootOnlyAsync(doc.Nodes, summaryDrafts, ct, activeEmbeddingGenerator, activeEmbeddingPolicy)
                    : await summaryService.SummarizeAsync(doc.Nodes, summaryDrafts, ct, activeEmbeddingGenerator, activeEmbeddingPolicy);
                doc.Nodes.Clear();
                doc.Nodes.AddRange(summarized);
                doc.SummaryPending = deferChildSummaries && summarized.Any(n =>
                    DocumentTreeSummaryService.IsDeferredSummaryNode(n) && n.SummaryText is null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                doc.SummaryPending = doc.Nodes.Any(DocumentTreeSummaryService.IsSummaryNode);
                System.Diagnostics.Activity.Current?.AddEvent(new("document.summary.deferred"));
            }
        }

        var rootMeta = DocumentSourceMeta.Deserialize(
            doc.Nodes.FirstOrDefault(n => n.NodeType == DocumentNodeType.Document)?.SourceMetaJson);

        var embedSw = Stopwatch.StartNew();
        var embedInputs = drafts.Select(d => EmbeddingText(doc.FileName, d, rootMeta, activeEmbeddingPolicy)).ToArray();

        stageContext?.Tracker.UpdateEmbed("Processing", 0, drafts.Count, 0, 0);
        if (stageContext is not null)
            await stageContext.ReportAsync(stage3FinalProgress, ct);

        var (embeddings, cachedEmbedCount) = drafts.Count > 0
            ? await EmbeddingBatchExecutor.GenerateInBatchesWithStatsAsync(activeEmbeddingGenerator, embedInputs, activeEmbeddingPolicy, ct)
            : ([], 0);
        doc.EmbeddingSignature = !string.IsNullOrWhiteSpace(pinnedEmbedding?.Signature)
            ? pinnedEmbedding.Signature
            : activeEmbeddingPolicy?.ModelSignature;

        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            doc.Chunks.Add(CreateDocumentChunk(doc.Id, draft, embeddings[i], draft.PageNumber, draft.IsOcr));
        }

        doc.EntityLinks.AddRange(DocumentEntityExtractor.Extract(doc));
        doc.Sheets.AddRange(SpreadsheetProfiles.Create(doc, sheets));

        embedSw.Stop();
        if (stageContext is not null)
        {
            stageContext.Tracker.UpdateEmbed("Ready", drafts.Count, drafts.Count, cachedEmbedCount, embedSw.ElapsedMilliseconds);
            await stageContext.ReportAsync(stage3FinalProgress, ct);
        }
        return doc;
    }

    private List<ChunkDraft> CreateChunkDrafts(
        IReadOnlyList<ParsedSegment> segments, DocumentTreeBuilder builder, int maxChars, int overlapChars)
    {
        var drafts = new List<ChunkDraft>();
        for (var segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
        {
            var segment = segments[segmentIndex];
            var nodeId = builder.Add(segment, segmentIndex);
            foreach (var draft in chunker.Chunk([segment], maxChars, overlapChars))
                drafts.Add(draft with { NodeId = nodeId, Index = drafts.Count });
        }
        return drafts;
    }

    private static DocumentChunk CreateDocumentChunk(
        Guid documentId, ChunkDraft draft, float[] embedding, int? pageNumber, bool isOcr)
        => new()
        {
            DocumentId = documentId,
            ChunkIndex = draft.Index,
            NodeId = draft.NodeId,
            Content = draft.Content,
            SectionTitle = draft.SectionTitle,
            PageNumber = pageNumber,
            SourceMetaJson = DocumentSourceMeta.Serialize(draft.SourceMeta),
            TokenEstimate = draft.TokenEstimate,
            IsOcr = isOcr,
            OcrConfidence = draft.OcrConfidence,
            NeedsReview = draft.NeedsReview,
            Embedding = embedding
        };

    private static PageProgress BuildStage3SummaryProgress(Stage3SegmentsManifest manifest)
    {
        var routes = manifest.Pages
            .GroupBy(p => p.RouteName)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var reviewPages = manifest.Pages
            .Where(p => p.NeedsReview)
            .Select(p => p.PageNumber)
            .Order()
            .ToArray();
        var stats = new PdfLayoutStats(
            manifest.Pages.Sum(p => p.Diagnostics.TotalDetected),
            manifest.Pages.Sum(p => p.Diagnostics.DiscardedNoiseCount),
            manifest.Pages.Sum(p => p.Diagnostics.KeptRegionCount),
            manifest.Pages.Sum(p => p.Diagnostics.CacheHits),
            manifest.Pages.Sum(p => p.Diagnostics.DuplicateCount));
        return new PageProgress(
            manifest.TotalPages,
            manifest.TotalPages,
            JsonSerializer.Serialize(new PdfRouteSummary(routes, reviewPages)),
            JsonSerializer.Serialize(stats));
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

    private string EmbeddingText(string fileName, ChunkDraft draft, DocumentSourceMeta? rootMeta = null, EmbeddingPolicy? policyOverride = null)
        => (policyOverride ?? embeddingPolicy)?.ContextualPrefix == true
            ? new EmbeddingContext(
                fileName, draft.PageNumber, draft.SectionTitle, rootMeta?.Category, rootMeta?.Tags)
                .Prefix(draft.Content)
            : draft.Content;

    public Task<DocumentChunk?> ReindexChunkAsync(
        Guid chunkId,
        string updatedContent,
        bool markReviewed,
        CancellationToken ct = default)
        => ReindexChunkAsync(chunkId, updatedContent, markReviewed, expectedRowVersion: null, errorCategory: null, actorAccountId: tenantContext.AccountId, ct: ct);

    public async Task<DocumentChunk?> ReindexChunkAsync(
        Guid chunkId,
        string updatedContent,
        bool markReviewed,
        long? expectedRowVersion,
        string? errorCategory,
        Guid? actorAccountId,
        CancellationToken ct = default,
        string? ocrProvider = null,
        string? ocrModel = null)
    {
        var normalized = TextNormalizer.Normalize(updatedContent);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new InvalidOperationException("Chunk content cannot be empty.");

        var pinned = embeddingTargetResolver is not null
            ? await embeddingTargetResolver.PinAsync(ct)
            : null;
        var activeGenerator = pinned?.Generator ?? embeddingGenerator;
        var activePolicy = pinned?.Policy ?? embeddingPolicy;
        var activeSig = !string.IsNullOrWhiteSpace(pinned?.Signature) ? pinned.Signature : activePolicy?.ModelSignature;

        var context = await store.GetEmbeddingContextAsync(chunkId, ct);
        if (context is null) return null;
        if (!string.IsNullOrWhiteSpace(context.DocumentEmbeddingSignature)
            && !string.IsNullOrWhiteSpace(activeSig)
            && !string.Equals(context.DocumentEmbeddingSignature, activeSig, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Cannot reindex a single chunk because the document uses embedding signature '{context.DocumentEmbeddingSignature}' while active embedding is '{activeSig}'. Re-embed the full document first.");
        }

        // Compute replacement embedding BEFORE opening the DB transaction so external HTTP I/O never holds DB locks.
        var input = activePolicy?.ContextualPrefix == true ? context.Prefix(normalized) : normalized;
        var embedding = await EmbeddingBatchExecutor.GenerateSingleAsync(activeGenerator, input, activePolicy, ct);
        var tokenEstimate = EmbeddingBatchExecutor.EstimateTokens(normalized);
        return await store.UpdateChunkWithCorrectionAsync(
            chunkId, normalized, embedding, tokenEstimate, !markReviewed,
            expectedRowVersion, errorCategory, actorAccountId, ocrProvider: ocrProvider, ocrModel: ocrModel, ct: ct);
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

        var settings = settingsProvider is not null ? await settingsProvider.GetCurrentAsync(ct) : null;
        var needsReviewThreshold = settings?.NeedsReviewThreshold ?? 0.75;
        var maxRegionsPerBatch = Math.Clamp(settings?.MaxRegionsPerBatch ?? 6, 1, OcrPageProcessor.MaxImages);

        var (results, batchDiagnostics, regionTelemetry, visionOcrMs) = await ExtractPageImagesInBatchesAsync(
            documentId, doc, pageNumber, images, maxRegionsPerBatch, ct);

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

        var maxChars = chunkingPolicy?.MaxChars ?? 800;
        var overlapChars = chunkingPolicy?.OverlapChars ?? 150;
        segments = ConsolidateSegmentsForChunking(segments, maxChars).ToArray();
        if (segments.Length == 0)
            throw new InvalidOperationException($"Re-OCR produced empty text for '{doc.FileName}' page {pageNumber}.");

        var (_, adaptiveReOcrSegments) = AdaptiveStructureChunker.Prepare(doc.FileName, segments, maxChars);
        var minConfidence = adaptiveReOcrSegments.Min(segment => segment.OcrConfidence ?? 0);
        var needsReview = adaptiveReOcrSegments.Any(segment => segment.NeedsReview);
        var tree = new DocumentTreeBuilder(doc);
        var drafts = CreateChunkDrafts(adaptiveReOcrSegments, tree, maxChars, overlapChars);
        if (drafts.Count == 0)
            throw new InvalidOperationException($"No chunks generated after Re-OCR for page {pageNumber}.");

        var pinned = embeddingTargetResolver is not null
            ? await embeddingTargetResolver.PinAsync(ct)
            : null;
        var activeGenerator = pinned?.Generator ?? embeddingGenerator;
        var activePolicy = pinned?.Policy ?? embeddingPolicy;
        var activeSig = !string.IsNullOrWhiteSpace(pinned?.Signature) ? pinned.Signature : activePolicy?.ModelSignature;
        if (!string.IsNullOrWhiteSpace(doc.EmbeddingSignature)
            && !string.IsNullOrWhiteSpace(activeSig)
            && !string.Equals(doc.EmbeddingSignature, activeSig, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Cannot re-OCR a single page because '{doc.FileName}' uses embedding signature '{doc.EmbeddingSignature}' while active embedding is '{activeSig}'. Re-embed the full document first.");
        }

        DocumentSourceMeta? rootMeta = null;
        if (treeStore is not null)
        {
            var treeSnapshot = await treeStore.GetTreeAsync(documentId, ct);
            var rootNode = treeSnapshot?.Nodes.FirstOrDefault(n => n.NodeType == DocumentNodeType.Document);
            rootMeta = DocumentSourceMeta.Deserialize(rootNode?.SourceMetaJson);
        }

        var embeddings = await EmbeddingBatchExecutor.GenerateInBatchesAsync(
            activeGenerator,
            drafts.Select(d => EmbeddingText(doc.FileName, d, rootMeta, activePolicy)).ToArray(),
            activePolicy,
            ct);

        var newChunks = new List<DocumentChunk>(drafts.Count);
        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            newChunks.Add(CreateDocumentChunk(documentId, draft, embeddings[i], pageNumber, isOcr: true));
        }

        var replaced = await pageChunkStore.ReplacePageChunksAsync(documentId, pageNumber, newChunks, ct, tree.Build());
        if (replaced is null) return null;

        await UpdateDiagnosticsAfterReOcrAsync(
            doc.TenantId, documentId, pageNumber, maxRegionsPerBatch, needsReviewThreshold,
            results, batchDiagnostics, regionTelemetry, visionOcrMs, ct);

        return new ReOcrPageResult(documentId, pageNumber, minConfidence, needsReview, replaced);
    }

    private async Task<(
        IReadOnlyList<OcrResult> Results,
        IReadOnlyList<OcrBatchDiagnostic> Batches,
        IReadOnlyList<OcrRegionTelemetry?> RegionTelemetry,
        long VisionOcrMs)> ExtractPageImagesInBatchesAsync(
        Guid documentId,
        KnowledgeDocument doc,
        int pageNumber,
        IReadOnlyList<OcrPageImageData> images,
        int maxRegionsPerBatch,
        CancellationToken ct)
    {
        var batches = BuildBoundedImageBatches(images, maxRegionsPerBatch, OcrPageProcessor.MaxImageBytes);
        var allResults = new OcrResult[images.Count];
        var allTelemetry = new OcrRegionTelemetry?[images.Count];
        var batchDiagnostics = new List<OcrBatchDiagnostic>(batches.Count);
        var sw = Stopwatch.StartNew();

        using (OcrIngestionScope.Begin(documentId, tenantContext.TenantId, tenantContext.AccountId,
                   assetAttemptId: doc.AssetAttemptId, prompts: prompts))
        {
            OcrIngestionScope.MarkLayoutPipeline();
            for (var batchIndex = 0; batchIndex < batches.Count; batchIndex++)
            {
                var slice = batches[batchIndex];
                var batchImages = slice.Select(item => item.Image).ToArray();
                var orderIndices = slice.Select(item => item.Index).ToArray();
                var telemetry = new OcrBatchTelemetry(batchImages.Length);
                IReadOnlyList<OcrResult> extracted;
                using (OcrIngestionScope.BeginBatchTelemetry(telemetry))
                {
                    extracted = await OcrPageProcessor.ExtractAsync(
                        ocrService!, batchImages, pageNumber, $"{doc.FileName} Page {pageNumber}", ct, bypassCache: true);
                }

                if (extracted.Count != batchImages.Length)
                    throw new InvalidDataException("OCR returned an incomplete region batch.");

                var batchHits = 0;
                var batchMisses = 0;
                var outcome = "Pass";
                string? batchError = null;
                for (var j = 0; j < slice.Count; j++)
                {
                    var globalIndex = slice[j].Index;
                    var res = extracted[j];
                    allResults[globalIndex] = res;
                    var tel = telemetry.Regions[j];
                    allTelemetry[globalIndex] = tel;
                    var hit = tel?.CacheHit ?? res.CacheHit;
                    if (hit) batchHits++;
                    else batchMisses++;
                    if (tel?.Outcome == "Unstructured")
                    {
                        outcome = "Unstructured";
                        batchError ??= tel.ErrorMessage ?? res.Warning;
                    }
                }

                batchDiagnostics.Add(new OcrBatchDiagnostic(
                    batchIndex,
                    Math.Max(telemetry.Attempts, batchHits == batchImages.Length ? 0 : 1),
                    outcome,
                    batchHits,
                    batchMisses,
                    orderIndices,
                    telemetry.BatchError ?? batchError));
            }
        }

        sw.Stop();
        return (allResults, batchDiagnostics, allTelemetry, sw.ElapsedMilliseconds);
    }

    private static List<List<(int Index, OcrPageImageData Image)>> BuildBoundedImageBatches(
        IReadOnlyList<OcrPageImageData> images,
        int maxCount,
        long maxBytes)
        => OcrPageProcessor.BuildTaskGroupedBatches(images, maxCount, maxBytes);

    private async Task UpdateDiagnosticsAfterReOcrAsync(
        Guid tenantId,
        Guid documentId,
        int pageNumber,
        int maxRegionsPerBatch,
        double needsReviewThreshold,
        IReadOnlyList<OcrResult> results,
        IReadOnlyList<OcrBatchDiagnostic> batches,
        IReadOnlyList<OcrRegionTelemetry?> telemetry,
        long visionOcrMs,
        CancellationToken ct)
    {
        if (diagnosticsStore is null) return;
        var existing = await diagnosticsStore.GetPageDiagnosticsAsync(tenantId, documentId, pageNumber, ct);
        if (existing is null || existing.Regions.Count == 0) return;

        var batchLookup = new Dictionary<int, int>();
        foreach (var batch in batches)
        {
            foreach (var regionIdx in batch.RegionOrderIndices)
                batchLookup[regionIdx] = batch.BatchIndex;
        }

        var updatedRegions = new List<OcrInspectedRegion>(existing.Regions.Count);
        var cacheHits = 0;
        var cacheMisses = 0;
        foreach (var region in existing.Regions)
        {
            var idx = region.OrderIndex;
            if (idx < 0 || idx >= results.Count)
            {
                updatedRegions.Add(region);
                continue;
            }

            var res = OcrQualityValidator.Assess(results[idx], region.RegionType, needsReviewThreshold);
            var tel = idx < telemetry.Count ? telemetry[idx] : null;
            var hit = tel?.CacheHit ?? res.CacheHit;
            if (hit) cacheHits++;
            else cacheMisses++;

            updatedRegions.Add(region with
            {
                BatchIndex = batchLookup.TryGetValue(idx, out var bIdx) ? bIdx : region.BatchIndex,
                PromptTask = tel?.PromptTask ?? region.PromptTask,
                PromptVersion = tel?.PromptVersion ?? region.PromptVersion,
                PromptHash = tel?.PromptHash ?? region.PromptHash,
                CacheHit = hit,
                Attempts = tel?.Attempts ?? (hit ? 0 : 1),
                Outcome = tel?.Outcome ?? (string.IsNullOrWhiteSpace(res.MarkdownText) ? "Empty" : "Pass"),
                ErrorMessage = tel?.ErrorMessage ?? res.Warning,
                MarkdownText = res.MarkdownText,
                NeedsReview = res.ForceNeedsReview,
                ValidationWarning = res.ValidationWarning ?? tel?.ValidationWarning,
                Escalated = tel?.Escalated ?? false,
                EscalationReason = tel?.EscalationReason,
                EscalatedModel = tel?.EscalatedModel
            });
        }

        var updated = existing with
        {
            MaxRegionsPerBatch = maxRegionsPerBatch,
            CacheHits = cacheHits,
            CacheMisses = cacheMisses,
            PageOutcome = "Ready",
            ErrorMessage = null,
            Timings = existing.Timings with { VisionOcrMs = visionOcrMs },
            Regions = updatedRegions,
            Batches = batches,
            CapturedAtUtc = DateTimeOffset.UtcNow
        };
        await diagnosticsStore.SavePageDiagnosticsAsync(tenantId, documentId, updated, previewPng: null, ct);
    }

    internal static IReadOnlyList<ParsedSegment> ConsolidateSegmentsForChunking(
        IReadOnlyList<ParsedSegment> segments,
        int maxChars)
    {
        var consolidated = new List<ParsedSegment>(segments.Count);
        foreach (var raw in segments)
        {
            var normalized = TextNormalizer.Normalize(raw.Text);
            if (string.IsNullOrWhiteSpace(normalized) || !normalized.Any(char.IsLetterOrDigit))
                continue;

            var title = raw.SectionTitle is null ? null : TextNormalizer.StripNul(raw.SectionTitle);
            var meta = SpreadsheetProfiles.CleanSheetMetadata(raw.SourceMeta);
            var current = normalized == raw.Text && title == raw.SectionTitle && meta == raw.SourceMeta
                ? raw : raw with { Text = normalized, SectionTitle = title, SourceMeta = meta };
            if (consolidated.Count > 0 && CanMergeOcrProse(consolidated[^1], current, maxChars))
            {
                var prev = consolidated[^1];
                var mergedConf = (prev.OcrConfidence, current.OcrConfidence) switch
                {
                    (double a, double b) => (double?)Math.Min(a, b),
                    (double a, null) => a,
                    (null, double b) => b,
                    _ => null
                };
                consolidated[^1] = prev with
                {
                    Text = prev.Text + "\n\n" + current.Text,
                    SectionTitle = !string.IsNullOrWhiteSpace(prev.SectionTitle) ? prev.SectionTitle : current.SectionTitle,
                    OcrConfidence = mergedConf,
                    NeedsReview = prev.NeedsReview || current.NeedsReview
                };
                continue;
            }

            consolidated.Add(current);
        }

        return DocumentTextPostProcessor.LinkCrossPageTables(consolidated);
    }

    private static bool CanMergeOcrProse(ParsedSegment prev, ParsedSegment curr, int maxChars)
    {
        if (!prev.IsOcr || !curr.IsOcr) return false;
        if (!prev.PageNumber.HasValue || prev.PageNumber != curr.PageNumber) return false;
        if (prev.Table is not null || curr.Table is not null) return false;
        if (prev.SourceMeta?.FigureIndex is not null || curr.SourceMeta?.FigureIndex is not null) return false;
        if (prev.SourceMeta?.Xpath is not null || curr.SourceMeta?.Xpath is not null) return false;
        // A merge retains only the first bbox. A new Markdown heading starts its own
        // chunk, and adjoining form cells must remain citable even on rotated pages.
        if (prev.SourceMeta?.Bbox is [var x1, var y1, var x2, var y2]
            && curr.SourceMeta?.Bbox is [var left, var bottom, var right, var top])
        {
            if (curr.Text.TrimStart().StartsWith('#')) return false;
            if (y1 == bottom && y2 == top && (x2 == left || x1 == right)) return false;
            if (x1 == left && x2 == right && (y2 == bottom || y1 == top)) return false;
        }
        if (IsAtomicMarkup(prev.Text) || IsAtomicMarkup(curr.Text)) return false;
        if (!SameTreePath(prev.TreePath, curr.TreePath)) return false;
        if (prev.Text.Length >= 220 && curr.Text.Length >= 220) return false;
        return prev.Text.Length + 2 + curr.Text.Length <= maxChars;
    }

    private static bool IsAtomicMarkup(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith("<table", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("```", StringComparison.Ordinal)
            || trimmed.StartsWith("~~~", StringComparison.Ordinal)
            || trimmed.StartsWith("$$", StringComparison.Ordinal);
    }

    private static bool SameTreePath(IReadOnlyList<DocumentBranch>? a, IReadOnlyList<DocumentBranch>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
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
