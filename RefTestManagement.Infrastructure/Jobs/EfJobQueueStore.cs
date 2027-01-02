using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

public sealed class EfJobQueueStore(
    RefTestManagementContext context,
    ILogger<EfJobQueueStore> logger,
    TimeProvider? timeProvider = null) : IJobQueueStore
{
    /// <summary>A competing transition was reloaded instead of committing the last queue-only save.</summary>
    public bool LastSaveSuperseded { get; private set; }

    private static readonly JobType[] ReceiptTypes = Enum.GetValues<JobType>().Where(Job.UsesMailReceipts).ToArray();

    private IQueryable<Job> Claimable(DateTime now, int maxAttempts, bool maintenance)
    {
        var due = context.Jobs.Where(job =>
            (job.Status == JobStatus.Pending || job.Status == JobStatus.Processing)
            && job.ExecuteAfter <= now && job.Attempts < maxAttempts
            && (job.LockedUntil == null || job.LockedUntil <= now));
        // A paused lease can only recover or hold. Do not lose the last retry while dispatch
        // is blocked. An enabled category ignores HeldUntil on its very next ordinary poll.
        return maintenance
            ? due.Where(job => (ReceiptTypes.Contains(job.JobType) || job.JobType == JobType.ResultEmail)
                && (job.HeldUntil == null || job.HeldUntil <= now))
            : due.Where(job => job.Status == JobStatus.Pending || job.Attempts + 1 < maxAttempts);
    }

    public async Task<IReadOnlyList<Guid>> GetReadyJobIdsAsync(
        DateTime now,
        int maxAttempts,
        int batchSize,
        CancellationToken cancellationToken,
        JobType[]? pausedTypes = null,
        bool maintenance = false)
    {
        var candidates = Claimable(now, maxAttempts, maintenance);
        if (pausedTypes is { Length: > 0 })
            candidates = maintenance
                ? candidates.Where(job => pausedTypes.Contains(job.JobType))
                : candidates.Where(job => !pausedTypes.Contains(job.JobType));
        else if (maintenance)
            return [];

        var ordered = maintenance
            ? candidates.OrderBy(job => job.HeldUntil ?? job.ExecuteAfter)
            : candidates.OrderBy(job => job.ExecuteAfter);
        return await ordered.ThenBy(job => job.Id)
            .Take(batchSize)
            .Select(job => job.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ExpiredFinalAttemptJob>> FailExpiredFinalAttemptJobsAsync(
        DateTime now,
        int maxAttempts,
        int batchSize,
        CancellationToken cancellationToken,
        JobType[]? pausedTypes = null,
        Func<JobType, CancellationToken, Task<bool>>? canExhaustLease = null)
    {
        var exhausted = context.Jobs
            .Where(job => job.Status == JobStatus.Processing
                          && job.Attempts + 1 >= maxAttempts
                          && (job.LockedUntil == null || job.LockedUntil <= now));
        if (pausedTypes is { Length: > 0 })
            exhausted = exhausted.Where(job => !pausedTypes.Contains(job.JobType));
        var candidateIds = await exhausted
            .OrderBy(job => job.LockedUntil)
            .Take(batchSize)
            .Select(job => job.Id)
            .ToListAsync(cancellationToken);

        var failedJobs = new List<ExpiredFinalAttemptJob>();
        foreach (var candidateId in candidateIds)
        {
            try
            {
                var job = await context.Jobs
                    .SingleOrDefaultAsync(candidate => candidate.Id == candidateId, cancellationToken);
                if (job is null || job.Status != JobStatus.Processing || job.LockedUntil > now ||
                    job.Attempts + 1 < maxAttempts)
                    continue;

                if (await UncertainDispatchAsync(job, cancellationToken))
                    job.RetireDelivery(JobDisposition.ReconciliationRequired, now);
                else if (canExhaustLease is not null && !await canExhaustLease(job.JobType, cancellationToken))
                {
                    // Retain the expired-claim evidence for legacy results. Their handler must
                    // see Reclaimed even if the abandoned lease was the first and only attempt.
                    if (job.JobType == JobType.ResultEmail)
                        continue;

                    // The dispatch state changed after candidate selection. Preserve the final retry.
                    job.Hold(now.AddMinutes(1));
                    await SaveChangesAsync(cancellationToken);
                    continue;
                }
                else if (!job.MarkAsFailedAfterAttemptsExhausted(now, maxAttempts,
                    await AbandonedLeaseCodeAsync(job, cancellationToken)))
                    continue;

                await context.SaveChangesWithRetryAsync(cancellationToken);
                failedJobs.Add(new ExpiredFinalAttemptJob(job.Id, job.JobType, job.Attempts));
                // Only the result intent can distinguish a failed lease from an unknown handoff.
                // The worker reports this case after reconciling that intent.
                if (job.JobType == JobType.ResultEmail)
                    continue;
                using var diagnostic = DiagnosticReference.Begin();
                var uncertain = job.ErrorMessage == JobDiagnosticCode.DispatchUncertain;
                OperationalDiagnostic.Write(logger, uncertain ? DiagnosticCode.DispatchUncertain : DiagnosticCode.LeaseExhausted,
                    DiagnosticOperation.Job, uncertain ? DiagnosticOutcome.ReviewRequired : DiagnosticOutcome.Terminal,
                    kind: job.JobType, attempt: job.Attempts, limit: maxAttempts);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception failure)
            {
                context.ChangeTracker.Clear();
                OperationalDiagnostic.Write(logger,
                    OperationalDiagnostic.Classify(failure, DiagnosticCode.WriteUnconfirmed),
                    DiagnosticOperation.Queue, DiagnosticOutcome.Unconfirmed);
            }
        }

        return failedJobs;
    }

    /// <summary>
    /// Takes exclusive ownership of a job with one conditional update, or returns null when a
    /// competing worker has already claimed it.
    /// </summary>
    /// <remarks>
    /// The update is atomic across the configured database providers. It advances the version
    /// because bulk updates bypass the concurrency-token interceptor, then reloads any tracked
    /// entity so later saves cannot overwrite the claim with stale values.
    /// </remarks>
    public async Task<Job?> ClaimJobAsync(
        Guid jobId,
        int maxAttempts,
        TimeSpan lockDuration,
        CancellationToken cancellationToken,
        bool maintenance = false)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var lockedUntil = now.Add(lockDuration);

        // ExecuteUpdate cannot return the previous status. Fence the observation by version
        // so only the worker that actually reclaimed a lease may refund it on a later pause.
        var previous = await context.Jobs.AsNoTracking().Where(job => job.Id == jobId)
            .Select(job => new { job.Status, job.Version }).SingleOrDefaultAsync(cancellationToken);
        if (previous is null)
            return null;

        var claimed = await Claimable(now, maxAttempts, maintenance)
            .Where(job => job.Id == jobId && job.Version == previous.Version)
            .ExecuteUpdateAsync(setters => setters
                    // A legacy retry or abandoned claim without a receipt key has no evidence
                    // of non-acceptance. Only fresh and previously held deliveries get this marker.
                    .SetProperty(job => job.Disposition, job =>
                        ReceiptTypes.Contains(job.JobType) &&
                        (job.Disposition == JobDisposition.Held || job.Disposition == JobDisposition.None &&
                            job.Status == JobStatus.Pending && job.Attempts == 0)
                            ? JobDisposition.AwaitingDispatch
                            : job.Disposition == JobDisposition.Held ? JobDisposition.None : job.Disposition)
                    .SetProperty(job => job.HeldUntil, (DateTime?)null)
                    .SetProperty(
                        job => job.Attempts,
                        job => !maintenance && job.Status == JobStatus.Processing ? job.Attempts + 1 : job.Attempts)
                    .SetProperty(job => job.Status, JobStatus.Processing)
                    .SetProperty(job => job.LockedUntil, lockedUntil)
                    .SetProperty(job => job.Version, job => job.Version + 1),
                cancellationToken);

        if (claimed == 0)
            return null;

        var tracked = context.ChangeTracker.Entries<Job>()
            .FirstOrDefault(entry => entry.Entity.Id == jobId);

        if (tracked is not null)
            await tracked.ReloadAsync(cancellationToken);

        var job = tracked?.Entity ?? await context.Jobs.FirstOrDefaultAsync(job => job.Id == jobId, cancellationToken);
        if (tracked?.State == EntityState.Detached || job?.Status != JobStatus.Processing ||
            job.Version != previous.Version + 1)
            return null;
        if (await UncertainDispatchAsync(job, cancellationToken))
        {
            job.RetireDelivery(JobDisposition.ReconciliationRequired, now);
            await SaveChangesAsync(cancellationToken);
            if (!LastSaveSuperseded)
                OperationalDiagnostic.Write(logger, DiagnosticCode.DispatchUncertain, DiagnosticOperation.Queue,
                    DiagnosticOutcome.ReviewRequired, kind: job.JobType, attempt: job.Attempts, limit: maxAttempts);
            return null;
        }
        job.RegisterClaim(maintenance, previous.Status == JobStatus.Processing);
        return job;
    }

    // Export handoffs use the request's delivery lease rather than a mail receipt. A
    // rejection clears it. Cleanup may cover unrelated requests, so never use its count.
    private async Task<string> AbandonedLeaseCodeAsync(Job job, CancellationToken ct)
    {
        if (job.JobType != JobType.PersonalDataExportDeliveryEmail)
            return JobDiagnosticCode.LeaseExhausted;

        PersonalDataExportDeliveryEmailPayload delivery;
        try { delivery = JobPayload.Deserialize<PersonalDataExportDeliveryEmailPayload>(job, logger); }
        catch (JobPayloadException) { return JobDiagnosticCode.LeaseExhausted; }

        return await context.PersonalDataExportRequests.AsNoTracking().AnyAsync(request =>
            request.Id == delivery.RequestId && request.VerifiedAt != null && request.LastDeliveryAttemptAt != null, ct)
            ? JobDiagnosticCode.DispatchUncertain : JobDiagnosticCode.LeaseExhausted;
    }

    // Neither a pre-upgrade retry without a binding nor an abandoned reservation proves
    // non-acceptance. Preserve the receipts as evidence, including during paused recovery.
    private async Task<bool> UncertainDispatchAsync(Job job, CancellationToken ct)
    {
        if (!Job.UsesMailReceipts(job.JobType))
            return false;
        if (job.ProtectedRecipientKey is null)
            return job.Disposition == JobDisposition.None;
        return await context.MailDispatchReceipts.AsNoTracking().AnyAsync(r => r.JobId == job.Id &&
            (r.State == DispatchState.Reserved || r.State == DispatchState.Uncertain), ct);
    }

    public async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        LastSaveSuperseded = false;
        try
        {
            // Receipt creation binds the key in another context. A tracked cancellation
            // can still see null on both sides, so explicitly clear that binding in SQL.
            foreach (var entry in context.ChangeTracker.Entries<Job>().Where(entry =>
                         entry.State == EntityState.Modified && entry.Entity.Status == JobStatus.Cancelled &&
                         Job.UsesMailReceipts(entry.Entity.JobType)))
                entry.Property(job => job.ProtectedRecipientKey).IsModified = true;
            await context.SaveChangesWithRetryAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count == 1 && ex.Entries[0].Entity is Job)
        {
            // A cancellation or a newer lease wins over this worker's completion, failure or
            // deferral. Only reconcile a queue-only save. Other writes must surface conflicts.
            var stale = ex.Entries[0];
            if (context.ChangeTracker.Entries().Any(entry => entry.Entity != stale.Entity
                && entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
                throw;
            await stale.ReloadAsync(cancellationToken);
            LastSaveSuperseded = true;
        }
    }

    public async Task<int> DeleteOldJobsAsync(
        DateTime completedCutoff,
        DateTime failedCutoff,
        CancellationToken cancellationToken)
    {
        var oldJobs = await context.Jobs
            .Where(job =>
                (job.Status == JobStatus.Completed && job.CompletedAt != null && job.CompletedAt < completedCutoff) ||
                ((job.Status == JobStatus.Failed || job.Status == JobStatus.Cancelled)
                 && job.CompletedAt != null && job.CompletedAt < failedCutoff))
            .ToListAsync(cancellationToken);

        if (oldJobs.Count == 0)
            return 0;

        context.Jobs.RemoveRange(oldJobs);
        await context.SaveChangesWithRetryAsync(cancellationToken);
        return oldJobs.Count;
    }
}
