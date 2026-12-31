using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests.Events;

namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

public enum ResultDeliveryStatus { Queued = 1, InFlight, Accepted, Superseded, Canceled, Reconciliation }

/// <summary>
/// A durable obligation for one completion and one content scope. The same Id follows every job
/// retry. The worker must load the current recipient and check publication before dispatch.
/// </summary>
public sealed class ResultDeliveryIntent : IHasDomainEvents
{
    private readonly List<IDomainEvent> _domainEvents = [];

    private ResultDeliveryIntent() { }

    public ResultDeliveryIntent(Guid refTestId, Guid completionKey, PublicationContent content,
        DateTime createdAtUtc, DateTime dueAtUtc, Guid? requestId = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(refTestId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(completionKey, Guid.Empty);
        if (content is not (PublicationContent.Score or PublicationContent.FullReview))
            throw new ArgumentOutOfRangeException(nameof(content));
        if (requestId == Guid.Empty)
            throw new ArgumentOutOfRangeException(nameof(requestId));
        if (createdAtUtc == default || createdAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentOutOfRangeException(nameof(createdAtUtc));
        // A converted legacy job may already be overdue at the time its intent is created.
        if (dueAtUtc == default || dueAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentOutOfRangeException(nameof(dueAtUtc));

        RefTestId = refTestId;
        CompletionKey = completionKey;
        Content = content;
        RequestId = requestId ?? Guid.Empty;
        CreatedAtUtc = createdAtUtc;
        DueAtUtc = dueAtUtc;
        ChangeStatus(ResultDeliveryStatus.Queued, createdAtUtc);
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid RefTestId { get; private set; }
    public Guid CompletionKey { get; private set; }
    public PublicationContent Content { get; private set; }

    /// <summary>Empty for automatic delivery. Nulls in a unique key would permit duplicates on some providers.</summary>
    public Guid RequestId { get; private set; }
    public bool IsAutomatic => RequestId == Guid.Empty;
    public ResultDeliveryStatus Status { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime DueAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public DateTime? DispatchStartedAtUtc { get; private set; }
    public DateTime? AcceptedAtUtc { get; private set; }
    public long Version { get; private set; }

    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();
    public void ClearDomainEvents() => _domainEvents.Clear();

    public void StartDispatch(DateTime nowUtc)
    {
        if (Status != ResultDeliveryStatus.Queued || nowUtc < DueAtUtc)
            throw new InvalidOperationException("The result delivery is not due.");
        ChangeStatus(ResultDeliveryStatus.InFlight, nowUtc);
        DispatchStartedAtUtc = nowUtc;
    }

    public void Accept(DateTime nowUtc)
    {
        if (Status != ResultDeliveryStatus.InFlight)
            throw new InvalidOperationException("No result delivery is in flight.");
        ChangeStatus(ResultDeliveryStatus.Accepted, nowUtc);
        AcceptedAtUtc = nowUtc;
    }

    /// <summary>Only a definite rejection can safely return to the ordinary retry queue.</summary>
    public void Retry(DateTime nowUtc)
    {
        if (Status != ResultDeliveryStatus.InFlight)
            throw new InvalidOperationException("No result delivery is in flight.");
        ChangeStatus(ResultDeliveryStatus.Queued, nowUtc);
        DispatchStartedAtUtc = null;
    }

    public void Reactivate(DateTime nowUtc)
    {
        if (!IsAutomatic || Status != ResultDeliveryStatus.Canceled)
            throw new InvalidOperationException("Only a canceled automatic stage may be re-enabled.");
        ChangeStatus(ResultDeliveryStatus.Queued, nowUtc);
    }

    public void Supersede(DateTime nowUtc)
    {
        if (!IsAutomatic || Content != PublicationContent.Score || Status != ResultDeliveryStatus.Queued)
            throw new InvalidOperationException("Only a queued automatic score can be superseded.");
        ChangeStatus(ResultDeliveryStatus.Superseded, nowUtc);
    }

    public void Cancel(DateTime nowUtc)
    {
        if (Status != ResultDeliveryStatus.Queued)
            throw new InvalidOperationException("Only a queued result delivery can be canceled.");
        ChangeStatus(ResultDeliveryStatus.Canceled, nowUtc);
    }

    /// <summary>Quarantine ambiguous legacy work or a dispatch with uncertain provider acceptance.</summary>
    public void MarkForReconciliation(DateTime nowUtc)
    {
        if (Status is not (ResultDeliveryStatus.Queued or ResultDeliveryStatus.InFlight))
            throw new InvalidOperationException("This result delivery is already resolved or quarantined.");
        ChangeStatus(ResultDeliveryStatus.Reconciliation, nowUtc);
    }

    private void ChangeStatus(ResultDeliveryStatus status, DateTime nowUtc)
    {
        if (nowUtc.Kind != DateTimeKind.Utc || nowUtc < UpdatedAtUtc)
            throw new ArgumentOutOfRangeException(nameof(nowUtc));
        Status = status;
        UpdatedAtUtc = nowUtc;
        Version++;
        _domainEvents.Add(new ResultDeliveryChangedEvent(RefTestId, CompletionKey, Content, IsAutomatic, status)
            { OccurredAt = nowUtc });
    }
}
