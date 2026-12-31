using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Domain.ExamSessions;

/// <summary>
/// A linked RefTest with its effective start deadline, including individual and legacy windows.
/// A failed roster entry without a RefTest contributes no attempt.
/// </summary>
public readonly record struct SessionPublicationAttempt(
    DateTime StartBeforeUtc,
    RefTestStatus Status,
    ExamEntryDisposition Disposition = ExamEntryDisposition.Active,
    bool IsAnonymized = false);

/// <summary>
/// Eligibility to close a sitting, calculated from one complete roster snapshot.
/// Only a committed close of the current cycle can trigger publication.
/// </summary>
public sealed class SessionPublicationWindow
{
    private SessionPublicationWindow(DateTime latestStartBeforeUtc, bool hasRunningAttempts)
    {
        LatestStartBeforeUtc = latestStartBeforeUtc;
        HasRunningAttempts = hasRunningAttempts;
    }

    public DateTime LatestStartBeforeUtc { get; }
    public bool HasRunningAttempts { get; }

    public static SessionPublicationWindow Calculate(DateTime sessionStartBeforeUtc,
        IEnumerable<SessionPublicationAttempt> attempts)
    {
        ArgumentNullException.ThrowIfNull(attempts);
        RequireUtc(sessionStartBeforeUtc);
        var latest = sessionStartBeforeUtc;
        var running = false;
        foreach (var attempt in attempts)
        {
            if (!Enum.IsDefined(attempt.Disposition))
                throw new RefTestValidationException("Unknown roster disposition.");
            if (attempt.Disposition != ExamEntryDisposition.Active || attempt.IsAnonymized)
                continue;

            RequireUtc(attempt.StartBeforeUtc);
            if (!Enum.IsDefined(attempt.Status))
                throw new RefTestValidationException("Unknown attempt status.");

            // Pending approvals and rejections may outlive their windows without an expiry sweep.
            if (attempt.StartBeforeUtc > latest)
                latest = attempt.StartBeforeUtc;

            // The completion path owns extensions, submission grace and final grading.
            // A timer reaching zero is never evidence that completion committed.
            running |= attempt.Status == RefTestStatus.InProgress;
        }

        return new SessionPublicationWindow(latest, running);
    }

    public bool CanCloseAt(DateTime nowUtc)
    {
        RequireUtc(nowUtc);
        return nowUtc >= LatestStartBeforeUtc && !HasRunningAttempts;
    }

    private static void RequireUtc(DateTime instant)
    {
        if (instant.Kind != DateTimeKind.Utc || instant == default)
            throw new RefTestValidationException("A publication window requires UTC instants.");
    }
}
