using System.Security.Cryptography;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace DocMind.Application.Services;

public sealed partial class DocumentIngestionService
{
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UploadDeadline = TimeSpan.FromMinutes(2);
    private const long DefaultMaxSpoolBytes = 50L * 1024 * 1024;
    private long EffectiveMaxSpoolBytes => Math.Clamp(uploadSizeBudget?.MaxBytes ?? DefaultMaxSpoolBytes, 1024L, 512L * 1024 * 1024);

    public Task<QueuedIngestionOutcome> ReprocessAsync(KnowledgeDocument source, CancellationToken ct)
        => ReprocessAsync(source, IngestionStage.Auto, ct);

    public Task<QueuedIngestionOutcome> ReprocessAsync(
        KnowledgeDocument source, IngestionStage startStage, CancellationToken ct = default)
        => ReprocessInternalAsync(source, allowFailedLatest: true, startStage, ct);

    public Task<QueuedIngestionOutcome> AdminReprocessAsync(KnowledgeDocument source, CancellationToken ct)
        => AdminReprocessAsync(source, IngestionStage.Auto, ct);

    public Task<QueuedIngestionOutcome> AdminReprocessAsync(
        KnowledgeDocument source, IngestionStage startStage, CancellationToken ct = default)
        => ReprocessInternalAsync(source, allowFailedLatest: true, startStage, ct);

    private async Task<QueuedIngestionOutcome> ReprocessInternalAsync(
        KnowledgeDocument source, bool allowFailedLatest, IngestionStage startStage, CancellationToken ct)
    {
        var key = DocumentObjectKeys.Original(tenantContext.TenantId, source.Id);
        if (source.TenantId != tenantContext.TenantId || source.OriginalObjectKey != key ||
            objectStorage is null || durableStore is null)
            throw new DocumentVersionConflictException("Reprocessing requires an active indexed or latest failed version with a stored original.");

        var siblings = await store.ListAsync(source.NotebookId, ct);
        var family = siblings.Where(d => d.LogicalDocKey == source.LogicalDocKey).ToArray();
        var latestVersion = family.OrderByDescending(d => d.Version).FirstOrDefault();
        var validStatus = (source.Status == DocumentStatus.Indexed && source.IsActive)
            || (allowFailedLatest && source.Status == DocumentStatus.Failed && latestVersion?.Id == source.Id);
        if (!validStatus)
            throw new DocumentVersionConflictException("Reprocessing requires the active indexed version or latest failed attempt.");

        await using var original = await objectStorage.OpenReadAsync(key, ct: ct)
            ?? throw new DocumentVersionConflictException("The original is unavailable.");

        var replacesId = source.IsActive ? source.Id : source.Id;
        var reprocessFlag = true;
        if (!source.IsActive)
        {
            var activeSibling = family.FirstOrDefault(d => d.IsActive && d.Status == DocumentStatus.Indexed);
            if (activeSibling is not null && activeSibling.ContentHash == source.ContentHash)
                replacesId = activeSibling.Id;
        }

        return await UploadDurablyAsync(original.Stream, source.FileName, source.ContentType, source.FileSizeBytes,
            source.NotebookId, replacesId, null, ct, source.ContentHash, reprocessFlag, startStage);
    }

    private async Task<QueuedIngestionOutcome> UploadDurablyAsync(Stream content, string fileName, string contentType,
        long fileSizeBytes, Guid? notebookId, Guid? replacesDocumentId, int? maxLogicalDocuments, CancellationToken ct,
        string? reprocessHash = null, bool? reprocessOverride = null, IngestionStage startStage = IngestionStage.Auto,
        string? logicalDocKeyOverride = null)
    {
        _ = ResolveParser(fileName, contentType);
        var target = notebookId ?? (await store.EnsureDefaultNotebookAsync(ct)).Id;
        var tenant = tenantContext.TenantId;
        var id = Guid.NewGuid();
        var key = DocumentObjectKeys.Original(tenant, id);
        await using var spool = CreateScratchFile();
        var hash = await SpoolAndHashAsync(content, spool, fileSizeBytes, ct);
        if (reprocessHash is not null && !hash.Equals(reprocessHash, StringComparison.OrdinalIgnoreCase))
            throw new DocumentVersionConflictException("The stored original failed verification.");
        var doc = new KnowledgeDocument
        {
            Id = id, TenantId = tenant, NotebookId = target,
            FileName = fileName, ContentType = contentType, FileSizeBytes = fileSizeBytes, ContentHash = hash,
            LogicalDocKey = string.IsNullOrWhiteSpace(logicalDocKeyOverride)
                ? DocumentVersionKey.FromFileName(fileName)
                : logicalDocKeyOverride,
            OriginalObjectKey = key, Status = DocumentStatus.Processing, IsActive = false
        };
        var job = new IngestionJob
        {
            TenantId = tenant, NotebookId = target, DocumentId = id,
            FileName = fileName, ContentType = contentType, ContentHash = hash, FileSizeBytes = fileSizeBytes,
            StagingPath = "", Status = IngestionJobStatus.Uploading, AccountId = tenantContext.AccountId,
            StartStage = startStage.ToWireName(),
            TraceParent = System.Diagnostics.Activity.Current?.Id
        };
        var reserved = await durableStore!.ReserveUploadAsync(
            doc, job, replacesDocumentId, maxLogicalDocuments, ct, reprocessOverride ?? reprocessHash is not null);
        if (reserved.Deduplicated)
            return new QueuedIngestionOutcome(reserved.Document, reserved.Job, Deduplicated: true);

        // The Uploading reservation allows a later reconciliation if object acknowledgement or job publication is interrupted.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(UploadDeadline);
        try
        {
            await objectStorage!.PutAsync(key, spool, "application/octet-stream", hash, deadline.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await durableStore.AbandonUploadAsync(job.Id, "Upload failed while persisting file to storage.", CancellationToken.None);
            throw;
        }
        if (!await durableStore.PublishUploadAsync(job.Id, ct))
            throw new DocumentVersionConflictException("The upload reservation is unavailable.");
        job.Status = IngestionJobStatus.Queued;
        return new QueuedIngestionOutcome(doc, job, Deduplicated: false);
    }

    public async Task ProcessClaimedJobAsync(IngestionLease lease, string? legacyStagingRoot, CancellationToken ct)
    {
        if (objectStorage is null || durableStore is null)
            throw new InvalidOperationException("Durable ingestion is unavailable.");
        var job = await store.GetJobAsync(lease.JobId, ct);
        if (job is null || job.LeaseId != lease.LeaseId) return;

        // The replica-facing worker renews the lease in a separate context while parser and provider calls are in flight.
        var tenant = tenantContext.TenantId;
        var checkpoints = new PdfCheckpoints(job, lease, durableStore, objectStorage);
        var attemptPrefix = DocumentObjectKeys.Figures(tenant, job.DocumentId, lease.LeaseId);
        try
        {
            var document = await store.GetAsync(job.DocumentId, ct)
                ?? throw new DocumentVersionConflictException("The upload document is unavailable.");
            var original = document.OriginalObjectKey;
            if (original is null)
            {
                original = DocumentObjectKeys.Original(tenant, document.Id);
                if (await objectStorage.GetInfoAsync(original, ct) is null)
                    await PromoteLegacyOriginalAsync(job, original, legacyStagingRoot, ct);
            }

            await using var stored = await objectStorage.OpenReadAsync(original, ct: ct)
                ?? throw new FileNotFoundException("The stored upload is missing.");
            await using var spool = CreateScratchFile();
            var hash = await SpoolAndHashAsync(stored.Stream, spool, job.FileSizeBytes, ct);
            if (!hash.Equals(job.ContentHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The stored upload no longer matches the accepted content.");

            var parser = ResolveParser(job.FileName, job.ContentType);
            var startStage = IngestionStageExtensions.TryParseWire(job.StartStage, out var parsedStage)
                ? parsedStage
                : IngestionStage.Auto;
            var tracker = new PdfStageProgressTracker(job.TotalPages ?? 0);
            object progressLock = new();
            var latestProgress = new PageProgress(
                job.ProcessedPages ?? 0,
                job.TotalPages ?? 0,
                job.RouteSummaryJson ?? "{}",
                job.LayoutStatsJson);

            var stageContext = new PdfStageRunContext(
                tenant,
                document.Id,
                job.ContentHash,
                startStage,
                stageStore,
                tracker,
                async (activeStage, _, stageJson, pageProgress, reportCt) =>
                {
                    bool saved;
                    if (pageProgress is null)
                    {
                        saved = await durableStore.SaveStageProgressAsync(
                            lease, activeStage.ToDisplayName(), stageJson, reportCt);
                    }
                    else
                    {
                        var snapshot = pageProgress with
                        {
                            CurrentStage = activeStage.ToDisplayName(),
                            StageProgressJson = stageJson
                        };
                        saved = await durableStore.SaveProgressAsync(
                            lease, snapshot, job.CheckpointJson ?? "{}", reportCt);
                    }
                    if (!saved)
                        throw new DocumentVersionConflictException("The ingestion lease expired.");
                });

            // Only invalidate requested downstream stages once before the first stage starts on this job,
            // so a reclaimed lease mid-run preserves newly written partial stage artifacts.
            if (string.IsNullOrEmpty(job.CurrentStage) && startStage != IngestionStage.Auto && stageStore is not null)
                await stageStore.InvalidateFromStageAsync(tenant, job.ContentHash, startStage, ct, document.CacheOwnerKey);

            var indexed = await BuildIndexedDocumentAsync(parser, spool, job.FileName, job.ContentType, job.FileSizeBytes,
                job.ContentHash, job.NotebookId, tenant, document.Id, job.AccountId, ct, lease.LeaseId,
                document.CacheOwnerKey, checkpoints, stageContext);
            indexed.OriginalObjectKey = original;
            if (await durableStore.FinalizeAsync(lease, indexed, ct))
            {
                if (IsLegacyPath(job, legacyStagingRoot))
                    TryDeleteFile(job.StagingPath);
                await checkpoints.CleanupAsync(true, ct);
            }
            // A successor may still need objects from a fenced attempt.
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            logger?.LogError(ex, "Durable ingestion failed for job {JobId} (doc {DocumentId}, stage {Stage}).",
                lease.JobId, job.DocumentId, job.CurrentStage ?? job.StartStage ?? "unknown");
            // Never expose raw upstream response bodies, secrets, or stack traces through the job API.
            var rootEx = ex is AggregateException agg ? agg.Flatten().InnerExceptions.FirstOrDefault() ?? ex : ex;
            var safeError = rootEx switch
            {
                AccountTotalOcrQuotaException => "Account OCR total page limit exceeded.",
                OcrQuotaExceededException { ResetAtUtc: null } => "OCR file limit exceeded.",
                OcrQuotaExceededException => "OCR daily limit exceeded.",
                System.Xml.XmlException => "Invalid XML or DTD is prohibited.",
                TimeoutException => "OCR processing timed out. Try lowering MaxRegionsPerBatch or increasing VisionOcrTimeoutSeconds.",
                InvalidOperationException ioe when ioe.Message.StartsWith("OCR_ENGINE_UNAVAILABLE:", StringComparison.Ordinal)
                    => ioe.Message.Length > 200 ? ioe.Message[..200] : ioe.Message,
                InvalidDataException ide when ide.Message.Length > 0
                    => ide.Message.Length > 200 ? ide.Message[..200] : ide.Message,
                System.ClientModel.ClientResultException cre when cre.Status > 0
                    => $"AI provider rejected the request (HTTP {cre.Status}). Check API key, model, or Settings -> Test AI.",
                System.ClientModel.ClientResultException { InnerException: HttpRequestException }
                    => "AI provider endpoint is unreachable. Check BaseUrl / Ollama status.",
                HttpRequestException hre when hre.StatusCode is { } sc
                    => $"AI provider request failed (HTTP {(int)sc}).",
                HttpRequestException => "AI provider endpoint is unreachable. Check BaseUrl / Ollama status.",
                _ => "Document processing failed."
            };
            // Delete this attempt only when ownership was conclusively failed in the database.
            if (await durableStore.FailAsync(lease, safeError, ct))
            {
                await objectStorage.DeletePrefixAsync(attemptPrefix, ct);
                await checkpoints.CleanupAsync(false, ct);
            }
        }
    }

    public async Task ReconcileUploadAsync(IngestionJob job, CancellationToken ct)
    {
        if (objectStorage is null || durableStore is null) return;
        var doc = await store.GetAsync(job.DocumentId, ct);
        if (doc?.OriginalObjectKey is not { } key) return;
        var info = await objectStorage.GetInfoAsync(key, ct);
        if (info is { } && info.Length == job.FileSizeBytes)
        {
            var hash = info.Sha256;
            if (hash is null)
            {
                await using var read = await objectStorage.OpenReadAsync(key, ct: ct);
                if (read is not null)
                    hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(read.Stream, ct));
            }
            if (string.Equals(hash, job.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                await durableStore.PublishUploadAsync(job.Id, ct);
                return;
            }
        }
        await durableStore.AbandonUploadAsync(job.Id, "The interrupted upload could not be recovered.", ct);
    }

    private async Task PromoteLegacyOriginalAsync(IngestionJob job, string key, string? stagingRoot, CancellationToken ct)
    {
        if (!IsLegacyPath(job, stagingRoot) || !File.Exists(job.StagingPath))
            throw new FileNotFoundException("The pre-upgrade upload is missing from the configured staging directory.");
        await using var input = File.OpenRead(job.StagingPath);
        await using var spool = CreateScratchFile();
        var hash = await SpoolAndHashAsync(input, spool, job.FileSizeBytes, ct);
        if (!hash.Equals(job.ContentHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The pre-upgrade upload does not match its saved checksum.");
        await objectStorage!.PutAsync(key, spool, "application/octet-stream", hash, ct);
    }

    private async Task<KnowledgeDocument> WaitForIndexedVersionAsync(Guid jobId, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        do
        {
            var job = await store.GetJobAsync(jobId, ct);
            if (job is null || job.Status == IngestionJobStatus.Failed)
                throw new InvalidOperationException(job?.ErrorMessage ?? "The ingestion job is unavailable.");
            if (job.Status == IngestionJobStatus.Ready && await store.GetAsync(job.DocumentId, ct) is { } doc)
                return doc;
        }
        while (await timer.WaitForNextTickAsync(ct));
        throw new OperationCanceledException(ct);
    }

    private static FileStream CreateScratchFile()
        => new(Path.Combine(Path.GetTempPath(), $"docmind-{Guid.NewGuid():N}.upload"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);

    private async Task<string> SpoolAndHashAsync(Stream input, FileStream spool, long expectedBytes, CancellationToken ct)
    {
        if (expectedBytes <= 0 || expectedBytes > EffectiveMaxSpoolBytes) throw new InvalidDataException("Upload size is outside the supported range.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long size = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) > 0)
        {
            size += count;
            if (size > expectedBytes) throw new InvalidDataException("The upload exceeds its declared size.");
            hash.AppendData(buffer.AsSpan(0, count));
            await spool.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        if (size != expectedBytes) throw new InvalidDataException("The upload differs from its declared size.");
        spool.Position = 0;
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool IsLegacyPath(IngestionJob job, string? root)
        => !string.IsNullOrEmpty(root) && !string.IsNullOrEmpty(job.StagingPath)
            && Path.GetFullPath(job.StagingPath) == Path.Combine(Path.GetFullPath(root), $"{job.Id:N}.bin");
}
