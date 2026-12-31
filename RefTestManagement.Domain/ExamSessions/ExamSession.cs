using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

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
        session._domainEvents.Add(new ExamSessionCreatedEvent(titleId, settings.ScoringPolicy) { OccurredAt = now });
        return session;
    }

    /// <summary>One-time adoption for future entries, including retries in locked sessions.</summary>
    public void AdoptScoringPolicy(ScoringPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (Settings.ScoringPolicy is not null)
            throw new InvalidOperationException("Session scoring is already fixed.");
        Settings = Settings.WithScoringPolicy(policy);
        Version = checked(Version + 1);
        _domainEvents.Add(new ExamSessionScoringAdoptedEvent(policy));
    }

    /// <summary>Replace only the timing defaults, preserving the original draw and other settings.</summary>
    public void ReplaceSchedule(RefTestSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (RosterLockedAtUtc.HasValue)
            throw new InvalidOperationException("The exam roster is locked.");
        if (Settings.Schedule != schedule)
            Settings = Settings.WithSchedule(schedule);
    }

    /// <summary>Include the roster version even when only a child differs from the selected defaults.</summary>
    public void ChangeSchedule(RefTestSchedule previous, RefTestSchedule replacement, DateTime now, int affectedCount,
        LegacySchedule? legacy = null)
    {
        if (previous == replacement && affectedCount == 0 && legacy == null)
            return;

        ReplaceSchedule(replacement);
        Version = checked(Version + 1);
        _domainEvents.Add(new ExamSessionScheduleChangedEvent(previous, replacement,
            Settings.ScheduleRevision!.Value, affectedCount, legacy) { OccurredAt = now });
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
