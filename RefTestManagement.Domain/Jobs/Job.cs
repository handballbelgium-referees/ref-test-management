namespace Handball.Belgium.RefTestManagement.Domain.Jobs;

/// <summary>
/// Represents a background job to be processed
/// </summary>
public class Job
{
    private Job(
        JobType jobType,
        string payload,
        DateTime executeAfter,
        Guid? privacyWithdrawalBatchId,
        Guid? refTestId,
        DateTime createdAt)
    {
        Id = Guid.NewGuid();
        JobType = jobType;
        Payload = payload;
        Status = JobStatus.Pending;
        Attempts = 0;
        CreatedAt = createdAt;
        ExecuteAfter = executeAfter;
        PrivacyWithdrawalBatchId = privacyWithdrawalBatchId;
        RefTestId = refTestId;
    }

    public Guid Id { get; private set; }

    /// <summary>
    /// Optimistic concurrency token — see <c>RefTest.Version</c> for why it is a plain counter
    /// rather than a database-native rowversion.
    /// </summary>
    /// <remarks>
    /// This does not guard the worker's claim: claiming is a conditional <c>UPDATE</c> that
    /// re-checks the job's state in SQL (see <c>BackgroundJobService.ClaimJobAsync</c>), which is
    /// atomic on its own. The token guards the ordinary tracked updates — completing, failing and
    /// cancelling a job — against a concurrent write built from a stale read.
    /// </remarks>
    public long Version { get; private set; } = 1;
    public JobType JobType { get; private set; }
    public string Payload { get; private set; }
    public JobStatus Status { get; private set; }
    public int Attempts { get; private set; }
    public DateTime? LockedUntil { get; private set; }
    /// <summary>Advance the detached claim only after its conditional renewal succeeded.</summary>
    public void ObserveExpirationRenewal(DateTime until)
    {
        if (JobType != JobType.RefTestExpiration || Status != JobStatus.Processing ||
            LockedUntil is null || until <= LockedUntil)
            throw new InvalidOperationException("Invalid expiration renewal.");
        Version = checked(Version + 1);
        LockedUntil = until;
    }

    public DateTime CreatedAt { get; private set; }
    public DateTime ExecuteAfter { get; private set; }
    public DateTime? CompletedAt { get; private set; }
    public string? ErrorMessage { get; private set; }
    public Guid? PrivacyWithdrawalBatchId { get; private set; }

    /// <summary>
    /// The RefTest a per-RefTest job (invitation, result, expiration) acts on, so cancelling a
    /// RefTest's jobs is an indexed lookup instead of a scan of every payload. Null for other job
    /// types and for jobs queued before the column existed.
    /// </summary>
    public Guid? RefTestId { get; private set; }

    /// <summary>Unique only while an expiry for this attempt version and action is outstanding.</summary>
    public string? ActiveExpirationKey { get; private set; }

    public static string ExpirationKey(Guid refTestId, long version, int action) =>
        FormattableString.Invariant($"{refTestId:N}:{version}:{action}");

    public static Job CreateExpiration(Guid refTestId, long version, int action, string payload,
        DateTime? executeAfter = null, DateTime? now = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        var job = Create(JobType.RefTestExpiration, payload, executeAfter, now: now, refTestId: refTestId);
        job.ActiveExpirationKey = ExpirationKey(refTestId, version, action);
        return job;
    }

    /// <summary>
    /// Creates a new job
    /// </summary>
    public static Job Create(
        JobType jobType,
        string payload,
        DateTime? executeAfter = null,
        Guid? privacyWithdrawalBatchId = null,
        DateTime? now = null,
        Guid? refTestId = null)
    {
        if (privacyWithdrawalBatchId is not null && jobType != JobType.PrivacyWithdrawalBatch)
            throw new ArgumentException(
                "Only privacy-withdrawal batch jobs can reference a batch.",
                nameof(privacyWithdrawalBatchId));
        if (privacyWithdrawalBatchId == Guid.Empty)
            throw new ArgumentException("A privacy-withdrawal batch id cannot be empty.", nameof(privacyWithdrawalBatchId));
        if (refTestId is not null
            && jobType is not (JobType.InvitationEmail or JobType.ResultEmail or JobType.RefTestExpiration))
            throw new ArgumentException("Only per-RefTest jobs can reference a RefTest.", nameof(refTestId));
        if (refTestId == Guid.Empty)
            throw new ArgumentException("A RefTest id cannot be empty.", nameof(refTestId));

        var createdAt = Clock(now);
        return new Job(jobType, payload, executeAfter ?? createdAt, privacyWithdrawalBatchId, refTestId, createdAt);
    }

    /// <summary>Links a legacy batch job to its batch after reading its ID-only payload.</summary>
    public bool AssociateWithPrivacyWithdrawalBatch(Guid batchId)
    {
        if (JobType != JobType.PrivacyWithdrawalBatch)
            throw new InvalidOperationException("Only privacy-withdrawal batch jobs can reference a batch.");
        if (batchId == Guid.Empty)
            throw new ArgumentException("A privacy-withdrawal batch id cannot be empty.", nameof(batchId));
        if (PrivacyWithdrawalBatchId is { } currentBatchId && currentBatchId != batchId)
            throw new InvalidOperationException("A privacy-withdrawal batch job cannot change its batch.");
        if (PrivacyWithdrawalBatchId == batchId)
            return false;

        PrivacyWithdrawalBatchId = batchId;
        return true;
    }

    /// <summary>
    /// Marks the job as processing and locks it. Re-locking a job that is already
    /// <see cref="JobStatus.Processing"/> means its previous lock expired without the worker
    /// reporting back, so that counts as a spent attempt — otherwise a job that strands on every
    /// pass would be reclaimed forever.
    /// </summary>
    /// <remarks>
    /// The worker does not call this. Claiming a job has to be a single conditional statement or
    /// two instances can claim the same row, so <c>BackgroundJobService.ClaimJobAsync</c> expresses
    /// the same transition in SQL. This method remains the readable definition of that transition
    /// and the one the unit tests pin; keep the two in step.
    /// </remarks>
    public void MarkAsProcessing(TimeSpan lockDuration, DateTime? now = null)
    {
        if (Status is not (JobStatus.Pending or JobStatus.Processing))
            throw new InvalidOperationException($"A job in '{Status}' status cannot be processed.");

        if (Status == JobStatus.Processing)
            Attempts++;

        Status = JobStatus.Processing;
        LockedUntil = Clock(now).Add(lockDuration);
    }

    /// <summary>
    /// Marks the job as completed
    /// </summary>
    public void MarkAsCompleted(DateTime? now = null)
    {
        // Cancelled and Failed are terminal: a worker that finishes after the job was cancelled or
        // failed elsewhere must not overwrite that outcome. Completed is allowed again so legacy
        // rows without CompletedAt can be stamped.
        if (Status is JobStatus.Cancelled or JobStatus.Failed)
            return;

        ActiveExpirationKey = null;
        Status = JobStatus.Completed;
        CompletedAt = Clock(now);
        LockedUntil = null;
        ErrorMessage = null;
    }

    /// <summary>
    /// Marks the job as failed and increments attempts
    /// </summary>
    public void MarkAsFailed(string errorMessage, int maxAttempts, DateTime? now = null)
    {
        // A cancelled job is terminal. Without this guard a worker that was already holding the
        // job when it was cancelled would return it to Pending on its next failure, and because
        // Cancel() clears the payload that leaves a runnable job with nothing to deserialize.
        if (Status == JobStatus.Cancelled)
            return;

        Attempts++;
        ErrorMessage = errorMessage;

        Status = Attempts >= maxAttempts ? JobStatus.Failed : JobStatus.Pending;

        // Stamp the terminal transition: cleanup keys its retention window off CompletedAt, so a
        // failed job that never sets it is retained forever.
        if (Status == JobStatus.Failed)
        {
            ActiveExpirationKey = null;
            CompletedAt = Clock(now);
        }

        LockedUntil = null;
    }

    /// <summary>
    /// Fails the job immediately, without leaving retries on the table. For errors that cannot
    /// possibly succeed on a retry — a payload that does not parse is the same payload next time.
    /// </summary>
    public void MarkAsPermanentlyFailed(string errorMessage, DateTime? now = null)
    {
        if (Status == JobStatus.Cancelled)
            return;

        Attempts++;
        ErrorMessage = errorMessage;
        ActiveExpirationKey = null;
        Status = JobStatus.Failed;
        CompletedAt = Clock(now);
        LockedUntil = null;
    }

    /// <summary>
    /// Marks an abandoned final-attempt lease as failed and counts its in-flight attempt.
    /// </summary>
    public bool MarkAsFailedAfterAttemptsExhausted(DateTime failedAt, int maxAttempts, string errorMessage)
    {
        if (Status != JobStatus.Processing
            || Attempts + 1 < maxAttempts
            || LockedUntil is { } lockedUntil && lockedUntil > failedAt)
            return false;

        Attempts++;
        ActiveExpirationKey = null;
        Status = JobStatus.Failed;
        CompletedAt = failedAt;
        ErrorMessage = errorMessage;
        LockedUntil = null;
        return true;
    }

    /// <summary>
    /// Cancels the job. Clears <see cref="Payload"/>: a cancelled job will never run, so its
    /// payload has no further use, and for participant-facing jobs it holds personal data (name,
    /// email, invitation token, scores, answers) that must not survive an erasure request.
    /// Callers that need the payload must read it before cancelling.
    /// </summary>
    public void Cancel(string reason, DateTime? now = null)
    {
        ActiveExpirationKey = null;
        Status = JobStatus.Cancelled;
        ErrorMessage = reason;
        LockedUntil = null;
        CompletedAt = Clock(now);
        Payload = string.Empty;
    }

    /// <summary>
    /// Checks if the job is ready to be processed. A <see cref="JobStatus.Processing"/> job whose
    /// lock has expired is included: its worker never reported back, and nothing else recovers it.
    /// </summary>
    public bool IsReadyToProcess(DateTime? now = null)
    {
        var at = Clock(now);
        if (Status != JobStatus.Pending && Status != JobStatus.Processing)
            return false;

        return ExecuteAfter <= at
               && (LockedUntil == null || LockedUntil <= at);
    }

    // ponytail: falls back to the system clock when a caller passes no time; make `now` required
    // once every caller (including tests) supplies TimeProvider time.
    private static DateTime Clock(DateTime? now) => now ?? DateTime.UtcNow;
}
