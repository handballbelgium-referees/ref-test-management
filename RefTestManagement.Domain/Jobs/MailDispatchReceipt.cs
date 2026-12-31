namespace Handball.Belgium.RefTestManagement.Domain.Jobs;

public enum JobDisposition
{
    None, Held, ReissueRequired, ReconciliationRequired, Obsolete,
    // A worker with durable reservation support claimed this job before any provider handoff.
    AwaitingDispatch
}
public enum DispatchState { Ready, Reserved, Accepted, Uncertain, Retired }

/// <summary>One opaque slot in the frozen recipient set. Only confirmed rejection can reopen a reservation.</summary>
public sealed class MailDispatchReceipt
{
    private MailDispatchReceipt() { }

    public Guid JobId { get; private set; }
    public string Slot { get; private set; } = null!;
    public DispatchState State { get; private set; }
    public long Version { get; private set; } = 1;
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    public static MailDispatchReceipt Create(Guid jobId, string slot, DateTime now)
    {
        if (jobId == Guid.Empty || slot is not { Length: 64 } || !slot.All(char.IsAsciiHexDigitUpper))
            throw new ArgumentException("Expected an opaque recipient slot.");
        return new() { JobId = jobId, Slot = slot, CreatedAt = now, UpdatedAt = now };
    }

    public void Transition(DispatchState next, DateTime now)
    {
        var allowed = State switch
        {
            DispatchState.Ready => next is DispatchState.Reserved or DispatchState.Retired,
            DispatchState.Reserved => next is DispatchState.Accepted or DispatchState.Uncertain or DispatchState.Ready,
            _ => false
        };
        if (!allowed) throw new InvalidOperationException("Invalid dispatch transition.");
        State = next;
        UpdatedAt = now;
    }
}
