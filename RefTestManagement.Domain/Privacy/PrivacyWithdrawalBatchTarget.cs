using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.Privacy;

/// <summary>Authority comes from the verified request, never from batch size.</summary>
public enum PrivacyWithdrawalAuthority
{
    UnknownLegacy = 0,
    SingleExam = 1,
    Mailbox = 2
}

/// <summary>Sanitized failure categories retained for operational recovery.</summary>
public enum PrivacyWithdrawalTargetFailureCode
{
    ProcessingFailed = 1,
    AttemptLimitReached = 2
}

/// <summary>
/// Durable per-RefTest progress for a privacy-withdrawal batch.
/// </summary>
/// <remarks>
/// Targets deliberately opt out of property-diff audit logging: their IDs are operational
/// processing state, while the parent batch records counts-only evidence.
/// </remarks>
public sealed class PrivacyWithdrawalBatchTarget : IHasDomainEvents
{
    private static readonly TimeSpan[] RetryBackoffs =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromHours(1)
    ];

    private static readonly IReadOnlyList<IDomainEvent> NoDomainEvents = Array.Empty<IDomainEvent>();

    private PrivacyWithdrawalBatchTarget()
    {
    }

    private PrivacyWithdrawalBatchTarget(Guid batchId, Guid refTestId)
    {
        Id = Guid.NewGuid();
        BatchId = batchId;
        RefTestId = refTestId;
    }

    public Guid Id { get; private set; }
    public long Version { get; private set; } = 1;
    public Guid BatchId { get; private set; }
    public Guid RefTestId { get; private set; }
    public PrivacyWithdrawalAuthority Authority { get; private set; }
    public Guid? MailboxReviewRequirementId { get; private set; }
    public DateTime? HeldAtUtc { get; private set; }
    public DateTime? PrivatelyHandledAtUtc { get; private set; }
    public DateTime? ErasureStartedAt { get; private set; }
    public int AttemptCount { get; private set; }
    public DateTime? NextAttemptAt { get; private set; }
    public DateTime? RetryExhaustedAt { get; private set; }
    public PrivacyWithdrawalTargetFailureCode? FailureCode { get; private set; }
    public DateTime? CompletedAt { get; private set; }

    /// <summary>The maximum number of durable attempts for one withdrawal target.</summary>
    public const int MaximumAttempts = 5;

    /// <inheritdoc />
    public IReadOnlyList<IDomainEvent> DomainEvents => NoDomainEvents;

    /// <summary>Creates a durable target that can be retried independently.</summary>
    public static PrivacyWithdrawalBatchTarget Create(Guid batchId, Guid refTestId,
        PrivacyWithdrawalAuthority authority = PrivacyWithdrawalAuthority.UnknownLegacy)
    {
        if (!Enum.IsDefined(authority))
            throw new ArgumentOutOfRangeException(nameof(authority));
        return new PrivacyWithdrawalBatchTarget(batchId, refTestId) { Authority = authority };
    }

    private bool ClosedOrHeld => CompletedAt is not null || PrivatelyHandledAtUtc is not null
        || HeldAtUtc is not null || MailboxReviewRequirementId is not null;

    private bool HasActiveAttempt => AttemptCount > 0 && NextAttemptAt is null && RetryExhaustedAt is null;

    private void ReturnCurrentAttempt()
    {
        if (!HasActiveAttempt)
            throw new InvalidOperationException("No active attempt to return.");
        AttemptCount--;
        ErasureStartedAt = null;
    }

    /// <summary>
    /// A policy hold returns the current erasure claim even when a competing writer detects
    /// the conflict first. Never refund a recorded failure in backoff or an exhausted retry.
    /// </summary>
    public bool HoldForReview(Guid requirementId, DateTime now, bool returnCurrentAttempt = false)
    {
        if (requirementId == Guid.Empty)
            throw new ArgumentException("A review requirement is required.", nameof(requirementId));
        if (ClosedOrHeld || Authority == PrivacyWithdrawalAuthority.SingleExam)
            return false;
        if (returnCurrentAttempt || (ErasureStartedAt is not null && HasActiveAttempt))
            ReturnCurrentAttempt();

        MailboxReviewRequirementId = requirementId;
        HeldAtUtc = now;
        return true;
    }

    /// <summary>Record the private outcome without counting it as automated erasure.</summary>
    public bool MarkPrivatelyHandled(DateTime now)
    {
        if (MailboxReviewRequirementId is null || HeldAtUtc is not { } held || now < held)
            return false;

        PrivatelyHandledAtUtc = now;
        MailboxReviewRequirementId = null;
        HeldAtUtc = null;
        NextAttemptAt = null;
        return true;
    }

    /// <summary>
    /// A fresh credential for this exact exam supersedes mailbox authority. Return a displaced
    /// in-flight erasure claim once. A held claim has already been returned, and recorded
    /// failures retain their backoff and retry budget.
    /// </summary>
    public bool AuthorizeSingleExam()
    {
        if (CompletedAt is not null || PrivatelyHandledAtUtc is not null
            || Authority == PrivacyWithdrawalAuthority.SingleExam)
            return false;

        if (!ClosedOrHeld && ErasureStartedAt is not null && HasActiveAttempt)
            ReturnCurrentAttempt();

        Authority = PrivacyWithdrawalAuthority.SingleExam;
        MailboxReviewRequirementId = null;
        HeldAtUtc = null;
        return true;
    }

    /// <summary>Persists that processing began before calling the per-record erasure service.</summary>
    public bool MarkErasureStarted(DateTime startedAt)
    {
        if (ErasureStartedAt is not null || ClosedOrHeld)
            return false;

        ErasureStartedAt = startedAt;
        return true;
    }

    /// <summary>Starts an attempt when the target is due and has not exhausted its retry bound.</summary>
    public bool TryStartAttempt(DateTime startedAt)
    {
        if (ClosedOrHeld
            || RetryExhaustedAt is not null
            || AttemptCount >= MaximumAttempts
            || NextAttemptAt is { } nextAttemptAt && nextAttemptAt > startedAt)
            return false;

        AttemptCount++;
        NextAttemptAt = null;
        return true;
    }

    /// <summary>
    /// Records a sanitized processing failure and either schedules bounded backoff or exhausts
    /// the target's attempt limit.
    /// </summary>
    public bool RecordProcessingFailure(DateTime failedAt)
    {
        if (ClosedOrHeld || RetryExhaustedAt is not null || AttemptCount == 0)
            return false;

        FailureCode = PrivacyWithdrawalTargetFailureCode.ProcessingFailed;
        if (AttemptCount >= MaximumAttempts)
        {
            RetryExhaustedAt = failedAt;
            NextAttemptAt = null;
        }
        else
        {
            NextAttemptAt = failedAt.Add(RetryBackoffs[AttemptCount - 1]);
        }

        return true;
    }

    /// <summary>Marks an attempt-limit reached after a worker stopped before recording failure.</summary>
    public bool MarkRetryLimitReached(DateTime failedAt)
    {
        if (ClosedOrHeld || RetryExhaustedAt is not null || AttemptCount < MaximumAttempts)
            return false;

        FailureCode = PrivacyWithdrawalTargetFailureCode.AttemptLimitReached;
        RetryExhaustedAt = failedAt;
        NextAttemptAt = null;
        return true;
    }

    /// <summary>Marks this target complete after erasure and subscription publication succeed.</summary>
    public bool MarkCompleted(DateTime completedAt)
    {
        if (ClosedOrHeld)
            return false;

        CompletedAt = completedAt;
        NextAttemptAt = null;
        return true;
    }

    /// <inheritdoc />
    public void ClearDomainEvents()
    {
    }
}
