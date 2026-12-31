namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

public enum InvitationMode
{
    Disabled,
    AsSoonAsEligible,
    AtOpening,
    Scheduled
}

/// <summary>
/// The resolved start window shared by a sitting and its attempts. Resolve wall times and
/// relative intervals once, so approval, late additions and retries keep the original deadline.
/// </summary>
public sealed record RefTestSchedule
{
    public const int MaxTimeZoneIdLength = 128;
    public const long MaxValiditySeconds = 3650L * 24 * 60 * 60;

    public RefTestSchedule(InvitationMode mode, DateTime? invitationAtUtc, DateTime opensAtUtc,
        DateTime startBeforeUtc, string timeZoneId, long? validitySeconds = null)
    {
        ValidateInstant(opensAtUtc);
        ValidateInstant(startBeforeUtc);
        if (invitationAtUtc is { } dispatch)
            ValidateInstant(dispatch);
        if (startBeforeUtc <= opensAtUtc)
            throw new RefTestValidationException("The start deadline must follow opening.");
        if (validitySeconds is { } seconds && (seconds is < 1 or > MaxValiditySeconds ||
            startBeforeUtc - opensAtUtc != TimeSpan.FromSeconds(seconds)))
            throw new RefTestValidationException("The validity interval must match the start window.");
        if (string.IsNullOrWhiteSpace(timeZoneId) || timeZoneId.Length > MaxTimeZoneIdLength)
            throw new RefTestValidationException("A time zone is required.");

        var validDispatch = mode switch
        {
            InvitationMode.Disabled or InvitationMode.AsSoonAsEligible => invitationAtUtc is null,
            InvitationMode.AtOpening => invitationAtUtc == opensAtUtc,
            InvitationMode.Scheduled => invitationAtUtc <= opensAtUtc,
            _ => false
        };
        if (!validDispatch)
            throw new RefTestValidationException("The invitation time does not match the delivery mode or opening.");

        Mode = mode;
        InvitationAtUtc = invitationAtUtc;
        OpensAtUtc = opensAtUtc;
        StartBeforeUtc = startBeforeUtc;
        TimeZoneId = timeZoneId;
        ValiditySeconds = validitySeconds;
    }

    public InvitationMode Mode { get; }
    public DateTime? InvitationAtUtc { get; }
    public DateTime OpensAtUtc { get; }
    public DateTime StartBeforeUtc { get; }
    public string TimeZoneId { get; }
    public long? ValiditySeconds { get; }

    // Keep an explicit cutoff and an equivalent relative interval interchangeable for delivery.
    internal bool HasSameTiming(RefTestSchedule other) =>
        (Mode == InvitationMode.Disabled) == (other.Mode == InvitationMode.Disabled)
        && InvitationAtUtc == other.InvitationAtUtc && OpensAtUtc == other.OpensAtUtc
        && StartBeforeUtc == other.StartBeforeUtc && TimeZoneId == other.TimeZoneId;

    private static void ValidateInstant(DateTime value)
    {
        // MySQL DATETIME starts at year 1000. Keep one precision across the four stores.
        if (value.Kind != DateTimeKind.Utc || value.Year < 1000 || value.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new RefTestValidationException("Schedule instants must be supported whole UTC seconds.");
    }
}
