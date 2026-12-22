using System.Globalization;

namespace Handball.Belgium.RefTestManagement.Application.Services;

/// <summary>
/// Parses the score percentage returned by the external IHF Rules Questions API.
/// </summary>
/// <remarks>
/// Extracted from <c>IHFRulesQuestionsService.CalculateScoreAsync</c> so it can be tested without
/// a live GraphQL endpoint. The scoring itself is the external service's responsibility; this is
/// the boundary where its answer becomes a number this system stores on a participant's result,
/// which makes it worth pinning.
///
/// The invariant culture is not a detail: the API returns a dot-decimal string, and parsing it
/// under a comma-decimal server locale would read "85.5" as 855 and hand a participant an
/// eight-hundred-percent pass. The parse is therefore explicitly culture-independent, and a value
/// it cannot read is rejected rather than defaulted, because silently scoring zero would look like
/// a failed exam instead of a failed integration.
/// </remarks>
public static class ScorePercentage
{
    /// <summary>Compare the raw percentage or the bank's formatted ratio.</summary>
    internal static bool Matches(double percentage, int points, int total)
    {
        if (total <= 0 || !double.IsFinite(percentage)) return false;

        // The bank uses the .NET percent formatter. Multiplying before Math.Round changes
        // midpoint results, e.g. 1/160 is formatted as 0.63% rather than 0.62%.
        var ratio = (double)points / total;
        return percentage == ratio * 100 || percentage == Formatted("P2") || percentage == Formatted("P3");

        double Formatted(string format) => double.Parse(
            ratio.ToString(format, CultureInfo.InvariantCulture).TrimEnd('%'), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Parses a percentage as returned by the scoring API, accepting both <c>"85.5%"</c> and
    /// <c>"85.5"</c>.
    /// </summary>
    /// <exception cref="FormatException">
    /// The value is null, empty, or not a finite culture-invariant number.
    /// </exception>
    public static double Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new FormatException("Invalid percentage format");

        var number = value.EndsWith('%') ? value[..^1] : value;

        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var percentage)
            || !double.IsFinite(percentage))
            throw new FormatException("Invalid percentage format");

        return percentage;
    }
}
