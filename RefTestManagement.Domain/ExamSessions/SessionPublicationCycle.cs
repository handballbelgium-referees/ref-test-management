namespace Handball.Belgium.RefTestManagement.Domain.ExamSessions;

/// <summary>One actual close of a sitting. A reopening preserves the close and starts a different cycle.</summary>
public sealed class SessionPublicationCycle
{
    private SessionPublicationCycle() { }

    public SessionPublicationCycle(Guid sessionId, long cycle, DateTime closedAtUtc)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(sessionId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cycle);
        if (closedAtUtc == default || closedAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentOutOfRangeException(nameof(closedAtUtc));

        SessionId = sessionId;
        Cycle = cycle;
        ClosedAtUtc = closedAtUtc;
    }

    public Guid SessionId { get; private set; }
    public long Cycle { get; private set; }
    public DateTime ClosedAtUtc { get; private set; }
    public DateTime? ReopenedAtUtc { get; private set; }

    public void Reopen(DateTime reopenedAtUtc)
    {
        if (ReopenedAtUtc is not null)
            throw new InvalidOperationException("This cycle was already reopened.");
        if (reopenedAtUtc.Kind != DateTimeKind.Utc || reopenedAtUtc < ClosedAtUtc)
            throw new ArgumentOutOfRangeException(nameof(reopenedAtUtc));

        ReopenedAtUtc = reopenedAtUtc;
    }
}
