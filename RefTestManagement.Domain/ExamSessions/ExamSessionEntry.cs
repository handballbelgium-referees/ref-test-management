using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Domain.ExamSessions;

public enum ExamEntryFailure
{
    Build,
    ApprovalNotification,
    Invitation
}

public enum ExamEntryDisposition
{
    Active,
    Withdrawn,
    Anonymized,
    Removed
}

/// <summary>
/// A confirmed roster place. The associated RefTest owns all successful participant details
/// and the current attempt status. Only a failed creation retains temporary matching material.
/// </summary>
public sealed class ExamSessionEntry : IHasDomainEvents
{
    public static readonly TimeSpan RetryWindow = TimeSpan.FromDays(7);
    private readonly List<IDomainEvent> _domainEvents = [];
    // Transient state belongs to this submission. A reloaded entry can only produce a retry.
    private ExamSessionOperation? _initialOperation;
    internal ExamSessionOperation? PendingOperation { get; private set; }

    private ExamSessionEntry() { }

    internal ExamSessionEntry(ExamSession session, Guid submissionId, Guid rowKey, int position, DateTime now)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(submissionId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(rowKey, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(position);
        SessionId = session.Id;
        SubmissionId = submissionId;
        SubmittedAtUtc = now;
        RowKey = rowKey;
        Position = position;
        _initialOperation = submissionId == session.CreationRequestId ? ExamSessionOperation.Create : ExamSessionOperation.Add;
        Record(ExamEntryAction.Added, now);
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid SessionId { get; private set; }
    /// <summary>The request ID of the original creation or addition, never replaced by a retry.</summary>
    public Guid SubmissionId { get; private set; }
    public DateTime SubmittedAtUtc { get; private set; }
    public Guid RowKey { get; private set; }
    public int Position { get; private set; }
    public long Version { get; private set; } = 1;
    public ExamEntryDisposition Disposition { get; private set; }
    public ExamEntryFailure? Failure { get; private set; }
    public string? ProtectedMatch { get; private set; }
    public byte[]? EmailLookupKey { get; private set; }
    public DateTime? RetryExpiresAtUtc { get; private set; }
    public int RejectedMatchCount { get; private set; }
    public DateTime? RetryBlockedUntilUtc { get; private set; }

    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();
    public void ClearDomainEvents() => _domainEvents.Clear();

    public bool CanRetry(DateTime now) =>
        PendingOperation == null && Disposition == ExamEntryDisposition.Active && Failure.HasValue && ProtectedMatch != null
        && RetryExpiresAtUtc > now && (RetryBlockedUntilUtc == null || RetryBlockedUntilUtc <= now);

    public void RecordFailure(ExamEntryFailure failure, string protectedMatch, byte[] emailLookupKey, DateTime now)
    {
        if (_initialOperation == null || Disposition != ExamEntryDisposition.Active)
            throw new InvalidOperationException("Only a new entry can receive a match check.");
        if (!Enum.IsDefined(failure))
            throw new ArgumentOutOfRangeException(nameof(failure));
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedMatch);
        if (emailLookupKey.Length != 32)
            throw new ArgumentException("Invalid mailbox lookup key.", nameof(emailLookupKey));

        PendingOperation = _initialOperation;
        _initialOperation = null;
        Failure = failure;
        ProtectedMatch = protectedMatch;
        EmailLookupKey = emailLookupKey.ToArray();
        RetryExpiresAtUtc = SubmittedAtUtc.Add(RetryWindow);
        Record(ExamEntryAction.Failed, now);
    }

    /// <summary>Another failed creation must never renew the original match or deadline.</summary>
    public void RecordRetryFailure(ExamEntryFailure failure, DateTime now)
    {
        EnsureRetryable(now);
        if (!Enum.IsDefined(failure))
            throw new ArgumentOutOfRangeException(nameof(failure));

        // Even a repeated failure with the same code must invalidate a concurrent retry.
        Version = checked(Version + 1);
        Failure = failure;
        PendingOperation = ExamSessionOperation.Retry;
        Record(ExamEntryAction.Retried, now);
    }

    public void LinkAttempt(RefTest attempt, DateTime now)
    {
        if (_initialOperation == null)
            EnsureRetryable(now);
        if (Disposition != ExamEntryDisposition.Active)
            throw new InvalidOperationException("This roster entry is no longer active.");

        attempt.LinkExamSessionEntry(Id);
        var action = _initialOperation.HasValue ? ExamEntryAction.Linked : ExamEntryAction.Retried;
        PendingOperation = _initialOperation ?? ExamSessionOperation.Retry;
        _initialOperation = null;
        Failure = null;
        ClearMatch();
        Record(action, now, attempt.Id);
    }

    public void RejectMatch(DateTime blockedUntilUtc, DateTime now)
    {
        EnsureRetryable(now);
        if (blockedUntilUtc <= now || blockedUntilUtc > RetryExpiresAtUtc)
            throw new ArgumentOutOfRangeException(nameof(blockedUntilUtc));

        RejectedMatchCount++;
        RetryBlockedUntilUtc = blockedUntilUtc;
        Record(ExamEntryAction.RetryRejected, now);
    }

    public bool ClearExpiredMatch(DateTime now)
    {
        if (RetryExpiresAtUtc is null || RetryExpiresAtUtc > now || ProtectedMatch is null)
            return false;

        ClearMatch();
        Record(ExamEntryAction.RetryExpired, now);
        return true;
    }

    /// <summary>Deleting an already withdrawn test must not change its anonymous classification.</summary>
    public void Exclude(ExamEntryDisposition reason, DateTime now)
    {
        var action = reason switch
        {
            ExamEntryDisposition.Withdrawn => ExamEntryAction.Withdrawn,
            ExamEntryDisposition.Anonymized => ExamEntryAction.Anonymized,
            ExamEntryDisposition.Removed => ExamEntryAction.Removed,
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };

        if (Disposition == reason || Disposition is ExamEntryDisposition.Withdrawn or ExamEntryDisposition.Removed)
            return;

        Disposition = reason;
        ClearMatch();
        Record(action, now);
    }

    private void EnsureRetryable(DateTime now)
    {
        if (!CanRetry(now))
            throw new InvalidOperationException("This roster entry cannot be retried.");
    }

    internal void ConfirmOutcome() => PendingOperation = null;

    private void ClearMatch()
    {
        ProtectedMatch = null;
        EmailLookupKey = null;
        RetryExpiresAtUtc = null;
        RetryBlockedUntilUtc = null;
        RejectedMatchCount = 0;
    }

    private void Record(ExamEntryAction action, DateTime now, Guid? refTestId = null) =>
        _domainEvents.Add(new ExamSessionEntryChangedEvent(SessionId, action, Failure, refTestId) { OccurredAt = now });
}
