using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.Privacy.Events;

namespace Handball.Belgium.RefTestManagement.Domain.Privacy;

/// <summary>Single strongest signal retained for a mailbox, in order of precedence.</summary>
public enum MailboxReviewReason
{
    ConflictingRecords = 1,
    ConfirmedSharing = 2,
    Dispute = 3
}

/// <summary>
/// An existing row always requires assistance. Its anniversary prompts review and never grants access.
/// The caller checks the remaining sources and unresolved work before physical removal.
/// </summary>
public sealed class MailboxReviewRequirement : IHasDomainEvents
{
    private readonly List<IDomainEvent> _domainEvents = [];
    private byte[] _emailLookupKey = null!;

    private MailboxReviewRequirement() { }

    public Guid Id { get; private set; }
    public byte[] EmailLookupKey => [.. _emailLookupKey];
    public MailboxReviewReason Reason { get; private set; }
    public DateTime RaisedAtUtc { get; private set; }
    public DateTime ReviewDueAtUtc { get; private set; }
    public long Version { get; private set; } = 1;
    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();

    public static MailboxReviewRequirement Raise(byte[] key, MailboxReviewReason reason, DateTime now)
    {
        if (key is not { Length: 32 })
            throw new ArgumentException("A mailbox lookup key is required.", nameof(key));
        if (!Enum.IsDefined(reason))
            throw new ArgumentOutOfRangeException(nameof(reason));

        var requirement = new MailboxReviewRequirement
        {
            Id = Guid.NewGuid(),
            _emailLookupKey = [.. key],
            Reason = reason,
            RaisedAtUtc = now,
            ReviewDueAtUtc = now.AddMonths(12)
        };
        requirement.Record(MailboxReviewChange.Raised, now);
        return requirement;
    }

    public bool IsDue(DateTime now) => now >= ReviewDueAtUtc;

    /// <summary>Discovering further evidence never postpones review or weakens a dispute.</summary>
    public bool Observe(MailboxReviewReason reason, DateTime now)
    {
        if (!Enum.IsDefined(reason))
            throw new ArgumentOutOfRangeException(nameof(reason));
        if (reason <= Reason)
            return false;

        Reason = reason;
        Record(MailboxReviewChange.Escalated, now);
        return true;
    }

    /// <summary>Only a documented private decision renews the annual review interval.</summary>
    public bool Retain(DateTime now)
    {
        var due = now.AddMonths(12);
        if (due <= ReviewDueAtUtc)
            return false;

        ReviewDueAtUtc = due;
        Record(MailboxReviewChange.Retained, now);
        return true;
    }

    /// <summary>
    /// The caller must take a versioned write on this requirement alongside the private disposition.
    /// The disposition concerns one interruption and does not change the review date.
    /// </summary>
    public void RecordInterruptionHandled(DateTime now) => Record(MailboxReviewChange.InterruptionHandled, now);

    /// <summary>Record removal immediately before deleting the row in the same transaction.</summary>
    public void Clear(DateTime now) => Record(MailboxReviewChange.Cleared, now);

    private void Record(MailboxReviewChange change, DateTime now) =>
        _domainEvents.Add(new MailboxReviewEvent(change) { OccurredAt = now });

    public void ClearDomainEvents() => _domainEvents.Clear();
}
