namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

public static class RefTestExpirationRules
{
    public static readonly TimeSpan DeadlineGrace = TimeSpan.FromSeconds(60);

    public static bool IsInProgressDue(
        DateTime startedAt,
        int maxTimeInMinutes,
        DateTime now)
        => RefTestDuration.CanProject(startedAt, maxTimeInMinutes)
           && startedAt.AddMinutes(maxTimeInMinutes).Add(DeadlineGrace) <= now;

    public static bool IsPendingDue(
        DateTime createdAt,
        DateTime? scheduledAt,
        TimeSpan expirationIfNotStarted,
        DateTime now)
    {
        var cutoff = now - expirationIfNotStarted;
        return createdAt <= cutoff && (scheduledAt == null || scheduledAt <= cutoff);
    }
}
