using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class InMemoryDocumentStore : IDurableIngestionStore
{
    public Task<UploadReservation> ReserveUploadAsync(KnowledgeDocument doc, IngestionJob job,
        Guid? replacesDocumentId, int? maxLogicalDocuments, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (state.TreeLock)
        {
            if (doc.TenantId != CurrentTenantId || job.TenantId != CurrentTenantId || job.DocumentId != doc.Id
                || !_notebooks.TryGetValue(doc.NotebookId, out var notebook) || notebook.TenantId != CurrentTenantId)
                throw new DocumentVersionConflictException("The notebook is unavailable.");

            if (replacesDocumentId is Guid replaces)
            {
                if (!_documents.TryGetValue(replaces, out var target) ||
                    target.TenantId != CurrentTenantId || target.NotebookId != doc.NotebookId)
                    throw new DocumentVersionConflictException("The replacement document is unavailable.");
                doc.LogicalDocKey = target.LogicalDocKey;
            }

            var family = _documents.Values.Where(item => item.TenantId == CurrentTenantId && item.NotebookId == doc.NotebookId
                && item.LogicalDocKey == doc.LogicalDocKey).OrderByDescending(item => item.Version).ToArray();
            var duplicate = family.FirstOrDefault(item => item.ContentHash == doc.ContentHash
                && (item.IsActive || item.Status == DocumentStatus.Processing));
            if (duplicate is not null)
            {
                var existing = _jobs.Values.FirstOrDefault(item => item.TenantId == CurrentTenantId && item.DocumentId == duplicate.Id);
                return Task.FromResult(new UploadReservation(duplicate, existing, true));
            }

            if (family.Length == 0 && maxLogicalDocuments is int limit
                && _documents.Values.Where(item => item.TenantId == CurrentTenantId)
                    .Select(item => (item.NotebookId, item.LogicalDocKey)).Distinct().Count() >= limit)
                throw new LogicalDocumentQuotaException(limit);

            doc.Version = checked((family.FirstOrDefault()?.Version ?? 0) + 1);
            doc.ReplacesDocumentId = family.FirstOrDefault()?.Id;
            doc.IsActive = false;
            _documents[doc.Id] = doc;
            _jobs[job.Id] = job;
            return Task.FromResult(new UploadReservation(doc, job, false));
        }
    }

    public Task<bool> PublishUploadAsync(Guid jobId, CancellationToken ct = default)
    {
        lock (state.TreeLock)
        {
            if (!_jobs.TryGetValue(jobId, out var job) || job.TenantId != CurrentTenantId || job.Status != IngestionJobStatus.Uploading)
                return Task.FromResult(false);
            job.Status = IngestionJobStatus.Queued;
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<IngestionJob>> ListUnfinishedUploadsAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        lock (state.TreeLock)
        {
            return Task.FromResult<IReadOnlyList<IngestionJob>>(_jobs.Values.Where(job => job.Status == IngestionJobStatus.Uploading
                && job.CreatedAtUtc < before).OrderBy(job => job.CreatedAtUtc).Take(32).ToArray());
        }
    }

    public Task AbandonUploadAsync(Guid jobId, string error, CancellationToken ct = default)
    {
        lock (state.TreeLock)
        {
            if (_jobs.TryGetValue(jobId, out var job) && job.TenantId == CurrentTenantId && job.Status == IngestionJobStatus.Uploading)
            {
                EndJob(job, IngestionJobStatus.Failed, error);
                if (_documents.TryGetValue(job.DocumentId, out var doc))
                {
                    doc.Status = DocumentStatus.Failed;
                    doc.ErrorMessage = error;
                }
                AddObjectDeletion(job.DocumentId);
            }
            return Task.CompletedTask;
        }
    }

    public Task<IngestionLease?> ClaimAsync(TimeSpan duration, Guid? jobId = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (state.TreeLock)
        {
            var now = Clock.GetUtcNow();
            var job = _jobs.Values.Where(item => (!jobId.HasValue || item.Id == jobId && item.TenantId == CurrentTenantId)
                && (item.Status == IngestionJobStatus.Queued || item.Status == IngestionJobStatus.Processing
                    && (item.LockedUntilUtc is null || item.LockedUntilUtc <= now)))
                .OrderBy(item => item.CreatedAtUtc).ThenBy(item => item.Id).FirstOrDefault();
            if (job is null) return Task.FromResult<IngestionLease?>(null);

            var lease = Guid.NewGuid();
            job.Status = IngestionJobStatus.Processing;
            job.Attempts++;
            job.LockedUntilUtc = now + duration;
            job.LeaseId = lease;
            return Task.FromResult<IngestionLease?>(new(job.Id, job.TenantId, lease));
        }
    }

    public Task<bool> RenewAsync(IngestionLease lease, TimeSpan duration, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (state.TreeLock)
        {
            if (OwnedJob(lease) is not { } job) return Task.FromResult(false);
            job.LockedUntilUtc = Clock.GetUtcNow() + duration;
            return Task.FromResult(true);
        }
    }

    public Task<bool> FinalizeAsync(IngestionLease lease, KnowledgeDocument document, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (state.TreeLock)
        {
            var job = OwnedJob(lease);
            if (job is null || document.Id != job.DocumentId || !_documents.TryGetValue(document.Id, out var reserved))
                return Task.FromResult(false);

            var active = _documents.Values.FirstOrDefault(doc => doc.TenantId == CurrentTenantId
                && doc.NotebookId == reserved.NotebookId && doc.LogicalDocKey == reserved.LogicalDocKey && doc.IsActive);
            var activate = active is null || active.Id == reserved.Id || active.Version < reserved.Version;
            if (activate && active is not null) active.IsActive = false;
            document.Status = DocumentStatus.Indexed;
            document.Version = reserved.Version;
            document.LogicalDocKey = reserved.LogicalDocKey;
            document.ReplacesDocumentId = reserved.ReplacesDocumentId;
            document.IsActive = activate;
            document.IsSelected = active?.IsSelected ?? reserved.IsSelected;
            document.OriginalObjectKey ??= reserved.OriginalObjectKey;
            document.AssetAttemptId = lease.LeaseId;
            _documents[document.Id] = document;
            EndJob(job, IngestionJobStatus.Ready, null);
            return Task.FromResult(true);
        }
    }

    public Task<bool> FailAsync(IngestionLease lease, string error, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (state.TreeLock)
        {
            if (OwnedJob(lease) is not { } job) return Task.FromResult(false);
            EndJob(job, IngestionJobStatus.Failed, error);
            if (_documents.TryGetValue(job.DocumentId, out var doc))
            {
                doc.Status = DocumentStatus.Failed;
                doc.ErrorMessage = error;
            }
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<ObjectDeletionIntent>> ListObjectDeletionsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ObjectDeletionIntent>>(state.ObjectDeletions.Values
            .OrderBy(item => item.CreatedAtUtc).Take(32).ToArray());

    public Task MarkObjectDeletionCompleteAsync(Guid documentId, CancellationToken ct = default)
    {
        state.ObjectDeletions.TryRemove((CurrentTenantId, documentId), out _);
        return Task.CompletedTask;
    }

    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    private IngestionJob? OwnedJob(IngestionLease lease)
        => _jobs.TryGetValue(lease.JobId, out var job) && job.TenantId == CurrentTenantId && job.TenantId == lease.TenantId
            && job.LeaseId == lease.LeaseId && job.Status == IngestionJobStatus.Processing
            && job.LockedUntilUtc > Clock.GetUtcNow() ? job : null;

    private void EndJob(IngestionJob job, IngestionJobStatus status, string? error)
    {
        job.Status = status;
        job.ErrorMessage = error;
        job.CompletedAtUtc = Clock.GetUtcNow();
        job.LockedUntilUtc = null;
        job.LeaseId = null;
    }

    private void AddObjectDeletion(Guid documentId)
        => state.ObjectDeletions.TryAdd((CurrentTenantId, documentId), new ObjectDeletionIntent
        {
            TenantId = CurrentTenantId, DocumentId = documentId, CreatedAtUtc = Clock.GetUtcNow()
        });
}
