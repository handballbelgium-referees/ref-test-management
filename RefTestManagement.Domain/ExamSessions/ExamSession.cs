using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.ExamSessions;

/// <summary>A single sitting, independent of other sittings sharing its title.</summary>
public sealed class ExamSession : IHasDomainEvents
{
    private readonly List<IDomainEvent> _domainEvents = [];

    private ExamSession() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CreationRequestId { get; private set; }
    public string Name { get; private set; } = null!;
    public Guid TitleId { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public ExamSessionSettings Settings { get; private set; } = null!;
    public DateTime? RosterLockedAtUtc { get; private set; }
    public long Version { get; private set; } = 1;

    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();
    public void ClearDomainEvents() => _domainEvents.Clear();

    public static ExamSession Create(
        Guid creationRequestId, string name, Guid titleId, ExamSessionSettings settings, DateTime now)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(creationRequestId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(titleId, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(name.Trim().Length, 256);
        ArgumentNullException.ThrowIfNull(settings);

        var session = new ExamSession
        {
            CreationRequestId = creationRequestId,
            Name = name.Trim(),
            TitleId = titleId,
            CreatedAtUtc = now,
            Settings = settings
        };
        session._domainEvents.Add(new ExamSessionCreatedEvent(titleId) { OccurredAt = now });
        return session;
    }

    /// <summary>First successful start wins, even if an individual test is later reset or removed.</summary>
    public void LockRoster(DateTime now)
    {
        if (RosterLockedAtUtc.HasValue)
            return;

        RosterLockedAtUtc = now;
        _domainEvents.Add(new ExamSessionRosterLockedEvent { OccurredAt = now });
    }

    public ExamSessionEntry AddEntry(Guid submissionId, Guid rowKey, int position, DateTime now)
    {
        if (RosterLockedAtUtc.HasValue)
            throw new InvalidOperationException("The exam roster is locked.");

        return new ExamSessionEntry(this, submissionId, rowKey, position, now);
    }

    /// <summary>Record the ordered results in the same save as the entries, attempts and jobs.</summary>
    public ExamSessionSubmission ConfirmSubmission(
        Guid requestId, ExamSessionOperation operation, IReadOnlyList<ExamSessionEntry> entries, DateTime now)
    {
        if (operation != ExamSessionOperation.Retry && RosterLockedAtUtc.HasValue)
            throw new InvalidOperationException("The exam roster is locked.");
        if ((operation == ExamSessionOperation.Create) != (requestId == CreationRequestId))
            throw new ArgumentException("The operation does not match the creation request.", nameof(requestId));

        // Touch the same row as first start. The concurrency interceptor always writes original + 1,
        // so an addition racing a start cannot commit against a stale, unlocked session.
        var committedVersion = operation == ExamSessionOperation.Create ? Version : checked(Version + 1);
        var receipt = new ExamSessionSubmission(Id, requestId, operation, entries, committedVersion, now);
        Version = committedVersion;
        return receipt;
    }
}
