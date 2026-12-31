using Handball.Belgium.RefTestManagement.Domain.Jobs;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

public sealed record ExpiredFinalAttemptJob(Guid JobId, JobType JobType, int Attempts);

public interface IJobQueueStore
{
    /// <summary>
    /// Select eligible IDs before applying the batch limit. Maintenance selects only paused
    /// categories, so expiry, receipt recovery and result planning can still make progress.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetReadyJobIdsAsync(
        DateTime now,
        int maxAttempts,
        int batchSize,
        CancellationToken cancellationToken,
        JobType[]? pausedTypes = null,
        bool maintenance = false);

    /// <summary>
    /// Fails expired processing leases that have no attempts left. The returned jobs were
    /// terminalized and saved; per-job persistence failures are logged and skipped.
    /// </summary>
    Task<IReadOnlyList<ExpiredFinalAttemptJob>> FailExpiredFinalAttemptJobsAsync(
        DateTime now,
        int maxAttempts,
        int batchSize,
        CancellationToken cancellationToken,
        JobType[]? pausedTypes = null,
        Func<JobType, CancellationToken, Task<bool>>? canExhaustLease = null);

    /// <summary>
    /// Atomically claims an eligible job. Returns null for a conflicting lease or when a
    /// previous handoff needs reconciliation before another attempt can be considered.
    /// </summary>
    Task<Job?> ClaimJobAsync(
        Guid jobId,
        int maxAttempts,
        TimeSpan lockDuration,
        CancellationToken cancellationToken,
        bool maintenance = false);

    /// <summary>Saves changes made to a claimed job by its handler or the worker.</summary>
    Task SaveChangesAsync(CancellationToken cancellationToken);

    /// <summary>Deletes completed and terminal jobs past their separate retention cutoffs.</summary>
    Task<int> DeleteOldJobsAsync(
        DateTime completedCutoff,
        DateTime failedCutoff,
        CancellationToken cancellationToken);
}
