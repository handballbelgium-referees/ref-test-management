using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// The numeric contract avoids the old culture-sensitive parsing boundary, where a comma-decimal
/// server could misread a percentage such as 85.5 as 855.
/// </summary>
public class ScorePercentageTests
{
    private static readonly ScoringPolicy Policy = new(new(80, 1, -1, 0, false, false),
        ScoringOrigin.Deployment, DateTime.UnixEpoch, 1);

    [Fact]
    public void ItUsesTheExactPointsRegardlessOfTheServerLocale()
    {
        var original = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("nl-BE");
            Assert.Equal((85.5, true), Policy.Grade(171, 200));
            Assert.Equal((0d, false), Policy.Grade(0, 4));
            Assert.Equal((100d, true), Policy.Grade(4, 4));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, -1)]
    [InlineData(-1, 4)]
    [InlineData(5, 4)]
    public void InvalidOfficialPointsNeverBecomeAZeroGrade(int score, int total) =>
        Assert.Throws<InvalidOperationException>(() => Policy.Grade(score, total));
}
