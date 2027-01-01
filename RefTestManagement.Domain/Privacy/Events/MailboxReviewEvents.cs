using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.Privacy.Events;

public enum MailboxReviewChange
{
    Raised,
    Escalated,
    Retained,
    InterruptionHandled,
    Cleared
}

/// <summary>Keep the decision on the review's random stream. Evidence belongs in the restricted register.</summary>
public sealed record MailboxReviewEvent(MailboxReviewChange Change) : DomainEventBase
{
    public override string ActionName => $"MailboxReview{Change}";
    public override object? GetChanges() => null;
}
