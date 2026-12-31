namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

public static class RefTestExpirationRules
{
    public static readonly TimeSpan DeadlineGrace = TimeSpan.FromSeconds(60);

    public static bool IsInProgressDue(
        DateTime startedAt,
        int maxTimeInMinutes,
        DateTime now)
        => startedAt.AddMinutes(maxTimeInMinutes).Add(DeadlineGrace) <= now;

    /// <summary>Legacy validity starts at the later of creation (or approval) and opening.</summary>
    public static bool IsPendingDue(
        DateTime createdAt,
        TimeSpan expirationIfNotStarted,
        DateTime now,
        DateTime? scheduledAt = null,
        DateTime? startBeforeUtc = null)
        => startBeforeUtc is { } cutoff
            ? now >= cutoff
            : now - (scheduledAt > createdAt ? scheduledAt.Value : createdAt) >= expirationIfNotStarted;
}
