namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

public static class RefTestDuration
{
    public const int MaximumMinutes = 24 * 60;
    public const string Error = "Enter a whole number of minutes between 1 and 1440, including extensions.";

    // Existing running tests keep their duration. Reserve space for the session's extra hour.
    public static bool CanProject(DateTime start, int minutes) =>
        minutes > 0 && (long)minutes + 60 <= (DateTime.MaxValue.Ticks - start.Ticks) / TimeSpan.TicksPerMinute;

    public static void Validate(long minutes, DateTime? start)
    {
        if (minutes is < 1 or > MaximumMinutes || start.HasValue && !CanProject(start.Value, (int)minutes))
            throw new RefTestValidationException(Error);
    }
}
