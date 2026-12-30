using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.ExamSessions;

// Deliberately project only server-generated identifiers and closed sets of codes.
// Never put a session name, a request key, a settings snapshot or a verifier into audit data.
public sealed record ExamSessionCreatedEvent(Guid TitleId) : DomainEventBase
{
    public override string ActionName => "ExamSessionCreated";
    public override object GetChanges() => new { TitleId };
}

public sealed record ExamSessionRosterLockedEvent : DomainEventBase
{
    public override string ActionName => "ExamSessionRosterLocked";
    public override object? GetChanges() => null;
}

public sealed record ExamSessionSubmittedEvent(Guid SessionId, ExamSessionOperation Operation, int Count)
    : DomainEventBase
{
    public override string ActionName => "ExamSessionSubmitted";
    public override object GetChanges() => new { SessionId, Operation = Operation.ToString(), Count };
}

public enum ExamEntryAction
{
    Added,
    Linked,
    Failed,
    Retried,
    Withdrawn,
    Anonymized,
    Removed,
    RetryExpired,
    RetryRejected
}

public sealed record ExamSessionEntryChangedEvent(
    Guid SessionId, ExamEntryAction Action, ExamEntryFailure? Failure = null, Guid? RefTestId = null)
    : DomainEventBase
{
    public override string ActionName => $"ExamSessionEntry{Action}";
    public override object GetChanges() => new { SessionId, RefTestId, Failure = Failure?.ToString() };
}
