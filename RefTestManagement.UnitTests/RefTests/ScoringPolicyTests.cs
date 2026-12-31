using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Hosting.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ScoringPolicyTests
{
    private static readonly DateTime Now = DateTime.UnixEpoch;
    private static readonly ScoringRules Default = new(80, 1, -1, 0, false, false);

    [Fact]
    public void AllPenaltyAndFlagCombinationsUseTheSameValidation()
    {
        foreach (var wrong in new[] { -1, 0 })
        foreach (var missed in new[] { -1, 0 })
        foreach (var negative in new[] { false, true })
        foreach (var all in new[] { false, true })
        {
            var rules = new ScoringRules(80, 1, wrong, missed, negative, all);
            var valid = wrong == -1 || (all && (missed == -1 || !negative));
            Assert.Equal(valid, rules.ValidationError() is null);
            if (valid)
                Assert.Equal(rules, RefTestScoringPolicy.Confirm(new(), Now, new(Default, rules), true).Rules);
            else
                Assert.Throws<ScoringException>(() => RefTestScoringPolicy.Confirm(new(), Now, new(Default, rules), true));
        }
    }

    [Theory]
    [InlineData(70, 3, 4, true)]
    [InlineData(75, 3, 4, true)]
    [InlineData(80, 3, 4, false)]
    [InlineData(67, 2, 3, false)]
    [InlineData(0, 0, 4, true)]
    [InlineData(0, -1, 4, false)]
    [InlineData(100, int.MaxValue, int.MaxValue, true)]
    public void ComparesUnroundedPoints(int threshold, int points, int total, bool passed)
    {
        var policy = RefTestScoringPolicy.Confirm(new() { PassingPercentage = threshold, NegativeScore = true }, Now);
        Assert.Equal((100d * points / total, passed), policy.Grade(points, total));
    }

    [Theory]
    [InlineData("PassingPercentage", "-1")]
    [InlineData("PassingPercentage", "101")]
    [InlineData("PassingPercentage", "1.5")]
    [InlineData("Correct", "2")]
    [InlineData("InCorrect", "1")]
    [InlineData("InCorrect", "0")]
    [InlineData("NotAnswered", "-2")]
    public void InvalidBoundSettingsFailAtStartup(string key, string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ScoreConfiguration:" + key] = value }).Build();
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddValidatedConfiguration<ScoreConfiguration>(config, "ScoreConfiguration"));
    }

    [Fact]
    public void MissingSettingsUseShippedDefaultsAndCannotInventAnOutcome()
    {
        var defaults = new ServiceCollection().AddValidatedConfiguration<ScoreConfiguration>(
            new ConfigurationBuilder().Build(), "ScoreConfiguration");
        var policy = RefTestScoringPolicy.Confirm(defaults, Now);
        Assert.Equal(Default, policy.Rules);
        var missingOrigin = JsonSerializer.Serialize(new { policy.Rules, policy.FrozenAtUtc, policy.Version });
        Assert.Throws<ArgumentException>(() => JsonSerializer.Deserialize<ScoringPolicy>(missingOrigin));
        Assert.Equal(policy, JsonSerializer.Deserialize<ScoringPolicy>(JsonSerializer.Serialize(policy)));
        Assert.Throws<InvalidOperationException>(() => policy.Grade(0, 0));
        Assert.Throws<InvalidOperationException>(() => policy.Grade(1, -1));
        Assert.Throws<InvalidOperationException>(() => policy.Grade(2, 1));
        Assert.Throws<InvalidOperationException>(() => policy.Grade(-1, 1));
        Assert.Equal(ScoringOutcome.Ungraded, ScoringResults.Read(false, null, policy, null, null));
        Assert.Equal(ScoringOutcome.PolicyUnknown, ScoringResults.Read(true, 0, null, null, null));
        Assert.Throws<InvalidOperationException>(() => ScoringResults.Read(true, 0, policy, null, null));
    }
}
