using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Domain.ExamSessions;

// Only project server-generated identifiers, operational dates and closed sets of codes.
// Never put a session name, a request key, a settings snapshot or a verifier into audit data.
public sealed record ExamSessionCreatedEvent(Guid TitleId, ScoringPolicy? ScoringPolicy = null,
    PublicationPolicy? PublicationPolicy = null) : DomainEventBase
{
    public override string ActionName => "ExamSessionCreated";
    public override object GetChanges() => new { TitleId, ScoringPolicy, PublicationPolicy };
}

public sealed record ExamSessionPublicationAdoptedEvent(PublicationPolicy Policy) : DomainEventBase
{
    public override string ActionName => "ExamSessionPublicationAdopted";
    public override object GetChanges() => Policy;
}

public sealed record ExamSessionPublicationClosedEvent(long Cycle) : DomainEventBase
{
    public override string ActionName => "ExamSessionPublicationClosed";
    public override object GetChanges() => new { Cycle };
}

public sealed record ExamSessionPublicationReopenedEvent(long Cycle, bool AnswerKeyExposed) : DomainEventBase
{
    public override string ActionName => "ExamSessionPublicationReopened";
    public override object GetChanges() => new { Cycle, AnswerKeyExposed };
}

/// <summary>Project only the changed schedule. The full settings include protected question IDs.</summary>
public sealed record ExamSessionScheduleChangedEvent(
    RefTestSchedule Previous, RefTestSchedule Current, long Revision, int AffectedCount, LegacySchedule? Legacy) : DomainEventBase
{
    public override string ActionName => "ExamSessionScheduleChanged";
    public override object GetChanges() => new { old = (object?)Legacy ?? Previous, @new = Current, Revision, AffectedCount };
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

public sealed record ExamSessionScoringAdoptedEvent(ScoringPolicy Policy) : DomainEventBase
{
    public override string ActionName => "ExamSessionScoringAdopted";
    public override object GetChanges() => Policy;
}
