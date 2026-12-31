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
    public long PublicationRevision { get; private set; } = 1;
    public long PublicationCycle { get; private set; } = 1;
    public DateTime? PublicationClosedAtUtc { get; private set; }
    public DateTime? NextPublicationCheckUtc { get; private set; }
    public bool AnswerKeyExposed { get; private set; }

    /// <summary>Serialize changes to eligibility, even after the roster locks. A scan recomputes the full window.</summary>
    public void TouchPublication(DateTime nowUtc)
    {
        if (nowUtc == default || nowUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentOutOfRangeException(nameof(nowUtc));
        if (Settings.PublicationPolicy is null)
            return;
        PublicationRevision = checked(PublicationRevision + 1);
        if (PublicationClosedAtUtc is null)
            NextPublicationCheckUtc = nowUtc;
    }

    public void DeferPublicationCheck(DateTime nextUtc)
    {
        if (PublicationClosedAtUtc.HasValue || Settings.PublicationPolicy is null)
            throw new InvalidOperationException("The sitting is not awaiting publication.");
        TouchPublication(nextUtc);
    }

    /// <summary>The cycle row and all releases are saved in one guarded transaction.</summary>
    public SessionPublicationCycle ClosePublication(SessionPublicationWindow window, DateTime nowUtc)
    {
        if (Settings.PublicationPolicy is null || PublicationClosedAtUtc.HasValue || !window.CanCloseAt(nowUtc))
            throw new InvalidOperationException("The sitting cannot be closed.");
        TouchPublication(nowUtc);
        PublicationClosedAtUtc = nowUtc;
        NextPublicationCheckUtc = null;
        _domainEvents.Add(new ExamSessionPublicationClosedEvent(PublicationCycle) { OccurredAt = nowUtc });
        return new SessionPublicationCycle(Id, PublicationCycle, nowUtc);
    }

    public void ReopenPublication(SessionPublicationCycle prior, DateTime nowUtc)
    {
        if (PublicationClosedAtUtc is null || prior.SessionId != Id || prior.Cycle != PublicationCycle ||
            Settings.PublicationPolicy is null || nowUtc < PublicationClosedAtUtc)
            throw new InvalidOperationException("The publication cycle changed.");
        prior.Reopen(nowUtc);
        PublicationClosedAtUtc = null;
        PublicationCycle = checked(PublicationCycle + 1);
        TouchPublication(nowUtc);
        _domainEvents.Add(new ExamSessionPublicationReopenedEvent(PublicationCycle, AnswerKeyExposed)
            { OccurredAt = nowUtc });
    }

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
            Settings = settings,
            NextPublicationCheckUtc = settings.PublicationPolicy is null ? null : settings.Schedule?.StartBeforeUtc ?? now
        };
        session._domainEvents.Add(new ExamSessionCreatedEvent(titleId, settings.ScoringPolicy, settings.PublicationPolicy)
            { OccurredAt = now });
        return session;
    }

    /// <summary>Initialize an old sitting once without changing the existing roster or schedule.</summary>
    public void AdoptPublication(PublicationPolicy policy, DateTime dueUtc)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (Settings.PublicationPolicy is not null || policy.Origin != PublicationOrigin.Upgrade ||
            dueUtc.Kind != DateTimeKind.Utc || dueUtc == default)
            throw new InvalidOperationException("Invalid session publication adoption.");
        Settings = Settings.WithPublicationPolicy(policy);
        NextPublicationCheckUtc = dueUtc;
        PublicationRevision = checked(PublicationRevision + 1);
        _domainEvents.Add(new ExamSessionPublicationAdoptedEvent(policy) { OccurredAt = policy.FrozenAtUtc });
    }

    /// <summary>Even after privacy erasure the answer key must be treated as previously disclosed.</summary>
    public void MarkAnswerKeyExposed()
    {
        if (AnswerKeyExposed)
            return;
        AnswerKeyExposed = true;
        PublicationRevision = checked(PublicationRevision + 1);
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
