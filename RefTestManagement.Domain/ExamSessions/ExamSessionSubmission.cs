using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.ExamSessions;

public enum ExamSessionOperation
{
    Create,
    Add,
    Retry
}

/// <summary>A null failure indicates a successfully created attempt at the time of this submission.</summary>
public sealed record ExamSessionOutcome(Guid EntryId, Guid RowKey, ExamEntryFailure? Failure);

/// <summary>Immutable replay receipt. Retrying an entry never rewrites an earlier receipt.</summary>
public sealed class ExamSessionSubmission : IHasDomainEvents
{
    private readonly List<IDomainEvent> _domainEvents = [];

    private ExamSessionSubmission() { }

    internal ExamSessionSubmission(
        Guid sessionId, Guid requestId, ExamSessionOperation operation,
        IReadOnlyList<ExamSessionEntry> entries, long committedVersion, DateTime now)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(requestId, Guid.Empty);
        if (!Enum.IsDefined(operation))
            throw new ArgumentOutOfRangeException(nameof(operation));
        var retry = operation == ExamSessionOperation.Retry;
        if (entries.Count is < 1 or > 200 || entries.Select(e => e.RowKey).Distinct().Count() != entries.Count
            || entries.Any(e => e.PendingOperation != operation || e.SessionId != sessionId
                || e.Disposition != ExamEntryDisposition.Active
                || (retry ? e.SubmissionId == requestId : e.SubmissionId != requestId)))
            throw new ArgumentException("Invalid entries for this submission.", nameof(entries));

        SessionId = sessionId;
        RequestId = requestId;
        Operation = operation;
        CommittedAtUtc = now;
        CommittedVersion = committedVersion;
        Outcomes = Array.AsReadOnly(entries.Select(e => new ExamSessionOutcome(e.Id, e.RowKey, e.Failure)).ToArray());
        foreach (var entry in entries)
            entry.ConfirmOutcome();
        _domainEvents.Add(new ExamSessionSubmittedEvent(sessionId, operation, entries.Count) { OccurredAt = now });
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid SessionId { get; private set; }
    public Guid RequestId { get; private set; }
    public ExamSessionOperation Operation { get; private set; }
    public DateTime CommittedAtUtc { get; private set; }
    public long CommittedVersion { get; private set; }
    public IReadOnlyList<ExamSessionOutcome> Outcomes { get; private set; } = null!;

    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();
    public void ClearDomainEvents() => _domainEvents.Clear();
}
