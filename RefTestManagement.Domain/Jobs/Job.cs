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
    public DateTime CreatedAt { get; private set; }
    public DateTime ExecuteAfter { get; private set; }
    public DateTime? HeldUntil { get; private set; }
    public JobDisposition Disposition { get; private set; }
    public string? ProtectedRecipientKey { get; private set; }

    /// <summary>Only this worker's maintenance claim is prohibited from sending after a mid-poll resume.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool IsDispatchMaintenance { get; private set; }

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool Reclaimed { get; private set; }
    private bool _refundReclaimOnHold;
    public DateTime? CompletedAt { get; private set; }
    /// <summary>A closed diagnostic code, never the exception or provider message. Cleared on success.</summary>
    public string? ErrorMessage { get; private set; }
    public Guid? PrivacyWithdrawalBatchId { get; private set; }

    /// <summary>
    /// The RefTest a per-RefTest job (invitation, result, expiration) acts on, so cancelling a
    /// RefTest's jobs is an indexed lookup instead of a scan of every payload. Null for other job
    /// types and for jobs queued before the column existed.
    /// </summary>
    public Guid? RefTestId { get; private set; }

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

        if (UsesMailReceipts(JobType) && (Disposition == JobDisposition.Held ||
            Status == JobStatus.Pending && Attempts == 0 && Disposition == JobDisposition.None))
            Disposition = JobDisposition.AwaitingDispatch;
        else
            ResumeDelivery();
        HeldUntil = null;
        IsDispatchMaintenance = false;
        Reclaimed = Status == JobStatus.Processing;
        _refundReclaimOnHold = Reclaimed;
        if (Status == JobStatus.Processing)
            Attempts++;

        Status = JobStatus.Processing;
        LockedUntil = Clock(now).Add(lockDuration);
    }

    public static bool UsesMailReceipts(JobType type) => type is JobType.InvitationEmail or JobType.ReportEmail
        or JobType.ApprovalDecisionEmail or JobType.ApprovalNotificationEmail;

    /// <summary>A pause discovered after a normal reclaim must refund that lease charge once.</summary>
    public void RegisterClaim(bool maintenance, bool reclaimed)
    {
        if (Status != JobStatus.Processing ||
            maintenance && !(UsesMailReceipts(JobType) || JobType == JobType.ResultEmail))
            throw new InvalidOperationException("Maintenance requires a claimed optional delivery.");
        IsDispatchMaintenance = maintenance;
        Reclaimed = reclaimed;
        _refundReclaimOnHold = reclaimed && !maintenance;
    }

    public void ProtectRecipientKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > 1024 || !UsesMailReceipts(JobType) || Status != JobStatus.Processing ||
            ProtectedRecipientKey is not null && ProtectedRecipientKey != key)
            throw new InvalidOperationException("Invalid delivery key binding.");
        ProtectedRecipientKey = key;
    }

    /// <summary>
    /// A corrected invitation gets a fresh dispatch scope, but no earlier due time or fresh
    /// retry budget. Apply every duplicate's restrictions before retiring the originals.
    /// </summary>
    public void PreserveInvitationLimits(int attempts, DateTime? heldUntil)
    {
        if (JobType != JobType.InvitationEmail || Status != JobStatus.Pending ||
            ProtectedRecipientKey != null || attempts < Attempts)
            throw new InvalidOperationException("Invalid invitation replacement.");
        Attempts = attempts;
        // A carried retry has never handed off in this scope. It must not look like a legacy
        // retry from before receipt-backed dispatch was introduced.
        if (attempts > 0) Disposition = JobDisposition.AwaitingDispatch;
        if (heldUntil is { } check) Hold(check);
    }

    /// <summary>Release a claim while keeping the semantic due time and retry budget intact.</summary>
    public void Hold(DateTime nextCheck)
    {
        if (Status is not (JobStatus.Pending or JobStatus.Processing)
            || !(UsesMailReceipts(JobType) || JobType == JobType.ResultEmail))
            throw new InvalidOperationException("Only pending mail can be held.");
        if (_refundReclaimOnHold && Attempts > 0)
            Attempts--;
        _refundReclaimOnHold = false;
        Status = JobStatus.Pending;
        LockedUntil = null;
        HeldUntil = nextCheck;
        Disposition = JobDisposition.Held;
    }

    public void ResumeDelivery()
    {
        if (Disposition != JobDisposition.Held) return;
        Disposition = JobDisposition.None;
        HeldUntil = null;
    }

    public void RetireDelivery(JobDisposition reason, DateTime now)
    {
        if (reason is not (JobDisposition.ReissueRequired or JobDisposition.ReconciliationRequired or JobDisposition.Obsolete)
            || Status is not (JobStatus.Pending or JobStatus.Processing))
            throw new InvalidOperationException("Invalid delivery disposition.");
        if (reason == JobDisposition.ReconciliationRequired)
        {
            Status = JobStatus.Failed;
            ErrorMessage = JobDiagnosticCode.DispatchUncertain;
            CompletedAt = now;
            LockedUntil = null;
        }
        else
        {
            Cancel(reason == JobDisposition.ReissueRequired
                ? JobDiagnosticCode.ReportReissueRequired
                : JobDiagnosticCode.DeliveryObsolete, now);
        }
        HeldUntil = null;
        Disposition = reason;
    }

    /// <summary>Commit the diagnostic alongside a final result intent entering reconciliation.</summary>
    public void RecordDispatchUncertainty()
    {
        if (JobType != JobType.ResultEmail || Status != JobStatus.Failed)
            throw new InvalidOperationException("Only a failed result delivery can require reconciliation.");
        ErrorMessage = JobDiagnosticCode.DispatchUncertain;
    }

    /// <summary>Release an early claim without consuming a retry or changing the delivery key.</summary>
    public void DeferUntil(DateTime executeAfter)
    {
        if (Status is not (JobStatus.Pending or JobStatus.Processing))
            throw new InvalidOperationException($"A job in '{Status}' status cannot be deferred.");

        ExecuteAfter = executeAfter;
        Status = JobStatus.Pending;
        LockedUntil = null;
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

        Status = JobStatus.Completed;
        Disposition = JobDisposition.None;
        HeldUntil = null;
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
        if (Status is JobStatus.Cancelled or JobStatus.Failed)
            return;

        Attempts++;
        ErrorMessage = JobDiagnosticCode.Normalize(errorMessage);

        Status = Attempts >= maxAttempts ? JobStatus.Failed : JobStatus.Pending;

        // Stamp the terminal transition: cleanup keys its retention window off CompletedAt, so a
        // failed job that never sets it is retained forever.
        if (Status == JobStatus.Failed)
            CompletedAt = Clock(now);

        LockedUntil = null;
    }

    /// <summary>
    /// Fails the job immediately, without leaving retries on the table. For errors that cannot
    /// possibly succeed on a retry — a payload that does not parse is the same payload next time.
    /// </summary>
    public void MarkAsPermanentlyFailed(string errorMessage, DateTime? now = null)
    {
        if (Status is JobStatus.Cancelled or JobStatus.Failed)
            return;

        Attempts++;
        ErrorMessage = JobDiagnosticCode.Normalize(errorMessage);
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
        Status = JobStatus.Failed;
        CompletedAt = failedAt;
        ErrorMessage = JobDiagnosticCode.Normalize(errorMessage, JobDiagnosticCode.LeaseExhausted);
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
        Status = JobStatus.Cancelled;
        Disposition = JobDisposition.None;
        ErrorMessage = JobDiagnosticCode.Normalize(reason, JobDiagnosticCode.JobCancelled);
        LockedUntil = null;
        CompletedAt = Clock(now);
        Payload = string.Empty;
        ProtectedRecipientKey = null;
        HeldUntil = null;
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
