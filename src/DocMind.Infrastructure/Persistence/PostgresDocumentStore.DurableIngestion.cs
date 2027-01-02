using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore : IDurableIngestionStore
{
    public async Task<UploadReservation> ReserveUploadAsync(KnowledgeDocument document, IngestionJob job,
        Guid? replacesDocumentId, int? maxLogicalDocuments, CancellationToken ct = default, bool reprocess = false)
    {
        if (document.TenantId != tenantContext.TenantId || job.TenantId != document.TenantId || job.DocumentId != document.Id)
            throw new InvalidOperationException("The ingestion reservation does not match the tenant document.");

        var owner = string.IsNullOrWhiteSpace(document.OwnerUserId) || document.OwnerUserId == AccessOwnership.SystemOwner
            ? tenantContext.GetOwnerUserId()
            : document.OwnerUserId;
        document.OwnerUserId = owner;
        document.CacheOwnerKey = AccessOwnership.ComputeCacheOwnerKey(owner, document.Visibility);
        job.OwnerUserId = owner;
        job.Visibility = document.Visibility;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({tenantContext.TenantId.ToString("D") + ":" + document.CacheOwnerKey}, 77699))", ct);
        await LockNotebookAsync(document.NotebookId, ct);
        if (replacesDocumentId is Guid replace)
        {
            var target = await OwnedMutableDocuments().AsNoTracking()
                .FirstOrDefaultAsync(doc => doc.Id == replace && doc.NotebookId == document.NotebookId && doc.DeletedFromWorkspaceAtUtc == null, ct)
                ?? throw new DocumentVersionConflictException("The replacement document is unavailable.");
            document.LogicalDocKey = target.LogicalDocKey;
        }

        // Scope deduplication and version chains by CacheOwnerKey so sibling users in a shared TenantId never collide.
        var familyAll = db.Documents.IgnoreQueryFilters().AsNoTracking()
            .Where(doc => doc.TenantId == tenantContext.TenantId
                && doc.NotebookId == document.NotebookId
                && doc.CacheOwnerKey == document.CacheOwnerKey
                && doc.LogicalDocKey == document.LogicalDocKey);
        var familyVisible = familyAll.Where(doc => doc.DeletedFromWorkspaceAtUtc == null);
        var latestAll = await familyAll.OrderByDescending(doc => doc.Version).FirstOrDefaultAsync(ct);
        var latestVisible = await familyVisible.OrderByDescending(doc => doc.Version).FirstOrDefaultAsync(ct);
        if (reprocess)
        {
            var latestId = latestVisible?.Id;
            var hasProcessing = await familyVisible.AnyAsync(doc => doc.Status == DocumentStatus.Processing, ct);
            var validTarget = await familyVisible.AnyAsync(doc => doc.Id == replacesDocumentId
                && doc.ContentHash == document.ContentHash
                && ((doc.IsActive && doc.Status == DocumentStatus.Indexed)
                    || (latestId != null && doc.Id == latestId && doc.Status == DocumentStatus.Failed)), ct);
            if (hasProcessing || !validTarget)
                throw new DocumentVersionConflictException("Reprocessing requires the active version or latest failed attempt with no pending replacement.");
        }
        var duplicate = await familyVisible.Where(doc => doc.ContentHash == document.ContentHash
                && ((!reprocess && doc.IsActive) || doc.Status == DocumentStatus.Processing))
            .OrderByDescending(doc => doc.Version).FirstOrDefaultAsync(ct);
        if (duplicate is not null)
        {
            var existingJob = await db.IngestionJobs.AsNoTracking().FirstOrDefaultAsync(item => item.DocumentId == duplicate.Id, ct);
            return new(duplicate, existingJob, true);
        }

        if (latestVisible is null && maxLogicalDocuments is int limit)
        {
            var ownedDocs = db.Documents.Where(doc => doc.DeletedFromWorkspaceAtUtc == null);
            if (!CanMutateSharedOrForeign)
                ownedDocs = ownedDocs.Where(doc => doc.OwnerUserId == owner && doc.Visibility == DocumentVisibility.PrivateOwnerOnly);
            var count = await ownedDocs
                .Select(doc => new { doc.NotebookId, doc.LogicalDocKey }).Distinct().CountAsync(ct);
            if (count >= limit) throw new LogicalDocumentQuotaException(limit);
        }
        document.Version = checked((latestAll?.Version ?? 0) + 1);
        document.ReplacesDocumentId = latestVisible?.Id;
        document.IsActive = false;
        db.Documents.Add(document);
        db.IngestionJobs.Add(job);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return new(document, job, false);
    }

    public async Task<bool> PublishUploadAsync(Guid jobId, CancellationToken ct = default)
        => await db.IngestionJobs.Where(job => job.Id == jobId && job.Status == IngestionJobStatus.Uploading)
            .ExecuteUpdateAsync(set => set.SetProperty(job => job.Status, IngestionJobStatus.Queued), ct) > 0;

    public async Task<IReadOnlyList<IngestionJob>> ListUnfinishedUploadsAsync(DateTimeOffset before, CancellationToken ct = default)
        => await db.IngestionJobs.IgnoreQueryFilters().AsNoTracking().Where(job =>
                job.Status == IngestionJobStatus.Uploading && job.CreatedAtUtc < before).OrderBy(job => job.CreatedAtUtc)
            .Take(32).ToListAsync(ct);

    public async Task AbandonUploadAsync(Guid jobId, string error, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var job = await db.IngestionJobs.FirstOrDefaultAsync(item => item.Id == jobId && item.Status == IngestionJobStatus.Uploading, ct);
        if (job is null) return;

        var changed = await db.IngestionJobs.Where(item => item.Id == jobId && item.Status == IngestionJobStatus.Uploading)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, IngestionJobStatus.Failed)
                .SetProperty(item => item.ErrorMessage, error).SetProperty(item => item.CompletedAtUtc, DateTimeOffset.UtcNow), ct);
        if (changed == 0) return;
        await UpdateDocumentStatusAsync(job.DocumentId, DocumentStatus.Failed, 0, error, ct);
        await AddObjectDeletionAsync(job.DocumentId, ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    public async Task<IngestionLease?> ClaimAsync(TimeSpan duration, Guid? jobId = null, CancellationToken ct = default)
    {
        var maxAttempts = Math.Clamp(ingestionOptions?.Value.MaxJobAttempts ?? 5, 1, 50);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH dead AS (
                UPDATE ingestion_jobs
                SET "Status" = {(int)IngestionJobStatus.Failed},
                    "ErrorMessage" = 'Ingestion exceeded maximum retry attempts.',
                    "CompletedAtUtc" = clock_timestamp(),
                    "LockedUntilUtc" = NULL,
                    "LeaseId" = NULL
                WHERE ({jobId}::uuid IS NULL OR "Id" = {jobId}::uuid)
                  AND "Status" = {(int)IngestionJobStatus.Processing}
                  AND "Attempts" >= {maxAttempts}
                  AND ("LockedUntilUtc" IS NULL OR "LockedUntilUtc" <= clock_timestamp())
                RETURNING "DocumentId"
            )
            UPDATE documents d
            SET "Status" = {(int)DocumentStatus.Failed},
                "ErrorMessage" = 'Ingestion exceeded maximum retry attempts.'
            FROM dead
            WHERE d."Id" = dead."DocumentId"
              AND d."Status" = {(int)DocumentStatus.Processing}
            """, ct);

        var leaseId = Guid.NewGuid();
        var jobs = await db.Database.SqlQuery<IngestionLease>($"""
            WITH candidate AS (
                SELECT "Id" FROM ingestion_jobs
                WHERE ({jobId}::uuid IS NULL OR "Id" = {jobId}::uuid)
                  AND (({jobId}::uuid IS NULL) OR "TenantId" = {tenantContext.TenantId})
                  AND "Attempts" < {maxAttempts}
                  AND ("Status" = {(int)IngestionJobStatus.Queued} OR
                       ("Status" = {(int)IngestionJobStatus.Processing}
                        AND ("LockedUntilUtc" IS NULL OR "LockedUntilUtc" <= clock_timestamp())))
                ORDER BY "CreatedAtUtc", "Id"
                LIMIT 1
                FOR UPDATE SKIP LOCKED
            )
            UPDATE ingestion_jobs job
            SET "Status" = {(int)IngestionJobStatus.Processing},
                "Attempts" = job."Attempts" + 1,
                "LockedUntilUtc" = clock_timestamp() + {duration},
                "LeaseId" = {leaseId}
            FROM candidate
            WHERE job."Id" = candidate."Id"
            RETURNING job."Id" AS "JobId", job."TenantId", job."LeaseId", job."OwnerUserId"
            """).ToListAsync(ct);
        return jobs.SingleOrDefault();
    }

    public async Task<bool> RenewAsync(IngestionLease lease, TimeSpan duration, CancellationToken ct = default)
        => await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ingestion_jobs SET "LockedUntilUtc" = clock_timestamp() + {duration}
            WHERE "Id" = {lease.JobId} AND "TenantId" = {tenantContext.TenantId}
                AND "LeaseId" = {lease.LeaseId} AND "Status" = {(int)IngestionJobStatus.Processing}
                AND "LockedUntilUtc" > clock_timestamp()
            """, ct) == 1;

    public async Task<bool> SaveProgressAsync(IngestionLease lease, PageProgress progress, string checkpoint, CancellationToken ct = default)
        => lease.TenantId == tenantContext.TenantId && await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ingestion_jobs SET "ProcessedPages" = {progress.ProcessedPages}, "TotalPages" = {progress.TotalPages},
                "RouteSummaryJson" = {progress.RouteSummaryJson}, "LayoutStatsJson" = {progress.LayoutStatsJson},
                "CurrentStage" = COALESCE({progress.CurrentStage}, "CurrentStage"),
                "StageProgressJson" = COALESCE({progress.StageProgressJson}, "StageProgressJson"),
                "CheckpointJson" = {checkpoint}
            WHERE "Id" = {lease.JobId} AND "TenantId" = {tenantContext.TenantId}
                AND "LeaseId" = {lease.LeaseId} AND "Status" = {(int)IngestionJobStatus.Processing}
                AND "LockedUntilUtc" > clock_timestamp()
            """, ct) == 1;

    public async Task<bool> SaveStageProgressAsync(IngestionLease lease, string currentStage, string stageProgressJson, CancellationToken ct = default)
        => lease.TenantId == tenantContext.TenantId && await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ingestion_jobs
            SET "CurrentStage" = {currentStage},
                "StageProgressJson" = {stageProgressJson}
            WHERE "Id" = {lease.JobId} AND "TenantId" = {tenantContext.TenantId}
                AND "LeaseId" = {lease.LeaseId} AND "Status" = {(int)IngestionJobStatus.Processing}
                AND "LockedUntilUtc" > clock_timestamp()
            """, ct) == 1;

    public async Task<bool> HasContentHashReferenceAsync(Guid tenantId, string contentHash, CancellationToken ct = default, string? cacheOwnerKey = null)
    {
        var hasDoc = string.IsNullOrWhiteSpace(cacheOwnerKey)
            ? await db.Documents.IgnoreQueryFilters()
                .AnyAsync(d => d.TenantId == tenantId && d.ContentHash == contentHash && d.DeletedFromWorkspaceAtUtc == null, ct)
            : await db.Documents.IgnoreQueryFilters()
                .AnyAsync(d => d.TenantId == tenantId && d.CacheOwnerKey == cacheOwnerKey && d.ContentHash == contentHash && d.DeletedFromWorkspaceAtUtc == null, ct);
        if (hasDoc) return true;

        var activeJobs = db.IngestionJobs.IgnoreQueryFilters()
            .Where(j => j.TenantId == tenantId && j.ContentHash == contentHash
                && (j.Status == IngestionJobStatus.Queued || j.Status == IngestionJobStatus.Processing || j.Status == IngestionJobStatus.Uploading));
        if (!string.IsNullOrWhiteSpace(cacheOwnerKey))
        {
            activeJobs = cacheOwnerKey == AccessOwnership.SharedCacheOwnerKey
                ? activeJobs.Where(j => j.Visibility == DocumentVisibility.TenantShared)
                : activeJobs.Where(j => j.Visibility == DocumentVisibility.PrivateOwnerOnly && j.OwnerUserId == cacheOwnerKey);
        }
        return await activeJobs.AnyAsync(ct);
    }

    public async Task<bool> FinalizeAsync(IngestionLease lease, KnowledgeDocument document, CancellationToken ct = default)
    {
        // Extend lease before acquiring row locks so background renewal does not contend on the same job row.
        await RenewAsync(lease, TimeSpan.FromMinutes(5), ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockNotebookAsync(document.NotebookId, ct);
        var job = await LockOwnedJobAsync(lease, ct);
        if (job is null || document.Id != job.DocumentId) return false;

        var reserved = await db.Documents.FirstOrDefaultAsync(doc => doc.Id == job.DocumentId, ct);
        if (reserved is null || reserved.DeletedFromWorkspaceAtUtc is not null) return false;
        var active = await db.Documents.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(doc =>
            doc.TenantId == reserved.TenantId
            && doc.NotebookId == reserved.NotebookId
            && doc.CacheOwnerKey == reserved.CacheOwnerKey
            && doc.LogicalDocKey == reserved.LogicalDocKey
            && doc.IsActive
            && doc.DeletedFromWorkspaceAtUtc == null, ct);
        var activate = active is null || active.Id == reserved.Id || active.Version < reserved.Version;
        if (activate && active is not null && active.Id != reserved.Id)
        {
            await db.Documents.IgnoreQueryFilters().Where(doc => doc.Id == active.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(doc => doc.IsActive, false), ct);
            await NullStaleVectorsForDocumentAsync(active.Id, ct);
        }

        document.Status = DocumentStatus.Indexed;
        document.OwnerUserId = reserved.OwnerUserId;
        document.Visibility = reserved.Visibility;
        document.CacheOwnerKey = reserved.CacheOwnerKey;
        document.Version = reserved.Version;
        document.LogicalDocKey = reserved.LogicalDocKey;
        document.ReplacesDocumentId = reserved.ReplacesDocumentId;
        document.IsActive = activate;
        document.IsSelected = active?.IsSelected ?? reserved.IsSelected;
        document.AssetAttemptId = lease.LeaseId;
        await SaveDocumentCoreAsync(document, ct);
        EndJob(job, IngestionJobStatus.Ready, null);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return true;
    }

    public async Task<bool> FailAsync(IngestionLease lease, string error, CancellationToken ct = default)
    {
        // A rolled-back FinalizeAsync leaves its pending writes tracked in this worker scope.
        db.ChangeTracker.Clear();
        error = TextNormalizer.StripNul(error);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var job = await LockOwnedJobAsync(lease, ct);
        if (job is null) return false;

        var updatedStageJson = PdfStageProgressTracker.MarkSummaryFailedJson(job.StageProgressJson, job.CurrentStage, error);
        if (updatedStageJson is not null)
            job.StageProgressJson = updatedStageJson;
        EndJob(job, IngestionJobStatus.Failed, error);
        await UpdateDocumentStatusAsync(job.DocumentId, DocumentStatus.Failed, 0, error, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return true;
    }

    public async Task<IReadOnlyList<ObjectDeletionIntent>> ListObjectDeletionsAsync(CancellationToken ct = default)
        => await db.Set<ObjectDeletionIntent>().IgnoreQueryFilters().AsNoTracking()
            .Where(item => item.DocumentId != Guid.Empty)
            .OrderBy(item => item.CreatedAtUtc)
            .Take(32).ToListAsync(ct);

    public async Task MarkObjectDeletionCompleteAsync(Guid documentId, CancellationToken ct = default)
        => await db.Set<ObjectDeletionIntent>().Where(item => item.DocumentId == documentId).ExecuteDeleteAsync(ct);

    private Task<int> AddObjectDeletionAsync(Guid documentId, CancellationToken ct)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO object_deletion_intents ("TenantId", "DocumentId", "CreatedAtUtc")
            VALUES ({tenantContext.TenantId}, {documentId}, clock_timestamp())
            ON CONFLICT ("TenantId", "DocumentId") DO NOTHING
            """, ct);

    private async Task LockNotebookAsync(Guid notebookId, CancellationToken ct)
    {
        var notebook = await db.Notebooks.FromSqlInterpolated($"""
            SELECT * FROM notebooks WHERE "Id" = {notebookId} AND "TenantId" = {tenantContext.TenantId} FOR UPDATE
            """).AsNoTracking().SingleOrDefaultAsync(ct);
        if (notebook is null) throw new DocumentVersionConflictException("The notebook is unavailable.");
    }

    private Task<IngestionJob?> LockOwnedJobAsync(IngestionLease lease, CancellationToken ct)
        => db.IngestionJobs.FromSqlInterpolated($"""
            SELECT * FROM ingestion_jobs
            WHERE "Id" = {lease.JobId} AND "TenantId" = {tenantContext.TenantId}
                AND "LeaseId" = {lease.LeaseId} AND "Status" = {(int)IngestionJobStatus.Processing}
                AND "LockedUntilUtc" > clock_timestamp()
            FOR UPDATE
            """).SingleOrDefaultAsync(ct);

    private static void EndJob(IngestionJob job, IngestionJobStatus status, string? error)
    {
        job.CheckpointJson = null;
        job.Status = status;
        job.ErrorMessage = error;
        job.CompletedAtUtc = DateTimeOffset.UtcNow;
        job.LockedUntilUtc = null;
        job.LeaseId = null;
    }
}
