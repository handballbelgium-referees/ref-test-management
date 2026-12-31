using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.RefTests.Events;

public sealed record RefTestPublicationAdoptedEvent(PublicationPolicy Policy, PublicationContent Content)
    : DomainEventBase
{
    public override string ActionName => "RefTestPublicationAdopted";
    public override object GetChanges() => new { Policy, Content = Content.ToString() };
}

/// <summary>Only newly granted stages have a trigger. A joint release may have two different triggers.</summary>
public sealed record RefTestPublishedEvent(Guid CompletionKey, PublicationTrigger? ScoreTrigger,
    PublicationTrigger? ReviewTrigger, long? Cycle) : DomainEventBase
{
    public override string ActionName => "RefTestPublished";
    public override object GetChanges() => new
    {
        CompletionKey, ScoreTrigger = ScoreTrigger?.ToString(), ReviewTrigger = ReviewTrigger?.ToString(), Cycle
    };
}

// Keep caller fingerprints, client request keys and preview data out of the audit stream.
public sealed record PublicationConfirmedEvent(int ScoresReleased, int ReviewsReleased, int Notifications,
    Guid? TargetId, long? Cycle)
    : DomainEventBase
{
    public override string ActionName => "PublicationConfirmed";
    public override object GetChanges() => new
    {
        TargetId, Cycle, Trigger = nameof(PublicationTrigger.Manual), ScoresReleased, ReviewsReleased, Notifications
    };
}

public sealed record ResultDeliveryChangedEvent(Guid RefTestId, Guid CompletionKey, PublicationContent Content,
    bool Automatic, ResultDeliveryStatus Status) : DomainEventBase
{
    public override string ActionName => "ResultDeliveryChanged";
    public override object GetChanges() => new
    {
        RefTestId, CompletionKey, Content = Content.ToString(), Automatic, Status = Status.ToString()
    };
}
