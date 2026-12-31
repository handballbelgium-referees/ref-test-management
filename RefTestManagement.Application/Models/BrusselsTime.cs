using System.Globalization;

namespace Handball.Belgium.RefTestManagement.Application.Models;

/// <summary>Presentation time for emails and exports. Persisted and queued dates remain UTC.</summary>
public static class BrusselsTime
{
    public const string ZoneId = "Europe/Brussels";
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById(ZoneId);

    // Database providers can return a UTC timestamp with DateTimeKind.Unspecified.
    public static DateTimeOffset ToLocal(DateTime utc) =>
        ToLocal(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)));

    public static DateTimeOffset ToLocal(DateTimeOffset instant) =>
        TimeZoneInfo.ConvertTime(instant, Zone);

    public static string Format(DateTime utc, CultureInfo culture, string format = "G") =>
        Format(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), culture, format);

    public static string Format(DateTimeOffset instant, CultureInfo culture, string format = "G")
    {
        var local = ToLocal(instant);
        return $"{local.ToString(format, culture)} {ZoneId} (UTC{local:zzz})";
    }
}
