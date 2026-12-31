using System.Collections.Immutable;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsResolverTests
{
    private static SettingsSnapshot Inherited(SettingsBaseline? baseline = null) =>
        SettingsResolver.Resolve(baseline ?? SettingsBaseline.Default, 0,
            ImmutableDictionary<SettingId, SettingValue>.Empty);

    [Fact]
    public void PhraseLanguageIsCheckedAfterApplyingTheDeploymentLock()
    {
        const SettingId id = SettingId.EnabledLanguages;
        var saved = SettingsResolver.Apply(Inherited(), [new(id, new(Languages: ["en"]))]);
        var deployment = SettingsBaseline.Default with { PhraseLanguage = "fr", Locks = [id] };
        var locked = SettingsResolver.Resolve(deployment, 1, saved.Overrides);
        Assert.Contains("fr", locked.Values.EnabledLanguages);
        Assert.Throws<SettingsValidationException>(() =>
            SettingsResolver.Resolve(deployment with { Locks = [] }, 1, saved.Overrides));
    }

    [Fact]
    public void DeploymentLockMasksSavedValueAndResetFollowsLatestEnvironment()
    {
        const SettingId id = SettingId.ScheduledDelayMinutes;
        var defaults = SettingsBaseline.Default;
        var original = defaults with
        {
            Values = defaults.Values with { DelayMinutes = 10 },
            Sources = defaults.Sources.SetItem(id, SettingSource.Environment)
        };
        var inherited = Inherited(original);
        Assert.Equal(SettingSource.Environment, inherited.Source(id));
        Assert.Equal(10, inherited.Values.DelayMinutes);
        var saved = SettingsResolver.Apply(inherited, [new(id, new(Number: 0))]);
        Assert.Equal(0, saved.Values.DelayMinutes);
        Assert.Equal(SettingSource.Saved, saved.Source(id));

        var latest = original with { Values = original.Values with { DelayMinutes = 15 } };
        var locked = SettingsResolver.Resolve(latest with { Locks = latest.Locks.Add(id) }, 1, saved.Overrides);
        Assert.Equal(15, locked.Values.DelayMinutes);
        Assert.Equal(SettingSource.Locked, locked.Source(id));
        Assert.Equal(0, locked.Overrides[id].Number);
        Assert.Throws<SettingsValidationException>(() => SettingsResolver.Apply(locked, [new(id, null)]));
        Assert.Throws<SettingsValidationException>(() => SettingsResolver.Apply(locked, [new(id, new(Number: 5))]));

        var unlocked = SettingsResolver.Resolve(latest, 1, locked.Overrides);
        Assert.Equal(0, unlocked.Values.DelayMinutes);
        Assert.Equal(SettingSource.Saved, unlocked.Source(id));
        var reset = SettingsResolver.Apply(unlocked, [new(id, null)]);
        Assert.Empty(reset.Overrides);
        Assert.Equal(15, reset.Values.DelayMinutes);
        Assert.Equal(SettingSource.Environment, reset.Source(id));
    }

    [Fact]
    public void EqualValueOverridePinsTheValueAcrossDeploymentChanges()
    {
        var current = Inherited();
        const SettingId id = SettingId.PassingPercentage;
        var percentage = current.Values.Scoring.PassingPercentage;
        var pinned = SettingsResolver.Apply(current, [new(id, new(Number: percentage))]);
        var changed = current.Values.Scoring with { PassingPercentage = (percentage + 1) % 101 };
        var latest = current.Baseline with { Values = current.Values with { Scoring = changed } };
        var afterRestart = SettingsResolver.Resolve(latest, 1, pinned.Overrides);
        Assert.Equal(percentage, afterRestart.Values.Scoring.PassingPercentage);
        Assert.Equal(SettingSource.Saved, afterRestart.Source(id));
    }

    [Fact]
    public void ScoringValidatesTheEntireBatchIncludingFalseZeroResetsAndLocks()
    {
        var defaults = SettingsBaseline.Default;
        var baseline = defaults with
        {
            Values = defaults.Values with { Scoring = new(80, 1, -1, 0, true, false) }
        };
        var current = Inherited(baseline);
        SettingsChange wrong = new(SettingId.InCorrect, new(Number: 0));
        SettingsChange negative = new(SettingId.NegativeScore, new(Flag: false));
        SettingsChange safeguard = new(SettingId.PenalizeGuessingStrategy, new(Flag: true));
        Assert.Throws<SettingsValidationException>(() => SettingsResolver.Apply(current, [wrong, negative]));
        Assert.Throws<SettingsValidationException>(() => SettingsResolver.Apply(current, [wrong, safeguard]));
        Assert.Empty(current.Overrides);
        var saved = SettingsResolver.Apply(current, [wrong, negative, safeguard]);
        Assert.Equal(new ScoringRules(80, 1, 0, 0, false, true), saved.Values.Scoring);
        Assert.False(saved.Overrides[negative.Id].Flag);
        Assert.Throws<SettingsValidationException>(() =>
            SettingsResolver.Apply(saved, [new(safeguard.Id, null)]));
        Assert.Throws<SettingsValidationException>(() => SettingsResolver.Resolve(
            baseline with { Locks = baseline.Locks.Add(negative.Id) }, 1, saved.Overrides));
        var reset = SettingsResolver.Apply(saved, [new(safeguard.Id, null), new(wrong.Id, null)]);
        Assert.Equal(-1, reset.Values.Scoring.InCorrect);
        Assert.False(reset.Values.Scoring.PenalizeGuessingStrategy);
    }

    [Fact]
    public void OverridesCannotConcealAnInvalidInheritedBaseline()
    {
        var baseline = SettingsBaseline.Default;
        var invalid = baseline with { Values = baseline.Values with { ValiditySeconds = 0 } };
        var validOverride = ImmutableDictionary<SettingId, SettingValue>.Empty
            .Add(SettingId.ExpirationIfNotStarted, new(Number: 60));
        Assert.Throws<SettingsValidationException>(() => SettingsResolver.Resolve(invalid, 1, validOverride));
    }

    [Fact]
    public void EnabledLanguagesPreserveOrderAndRequireUniqueSupportedLocalesIncludingPhraseLanguage()
    {
        var current = Inherited(SettingsBaseline.Default with { PhraseLanguage = "en" });
        SettingsSnapshot Select(params string[] languages) =>
            SettingsResolver.Apply(current, [new(SettingId.EnabledLanguages, new(Languages: [.. languages]))]);

        Assert.Equal(new[] { "fr", "en", "nl" }, Select("fr", "en", "nl").Values.EnabledLanguages);
        Assert.Throws<SettingsValidationException>(() => Select());
        Assert.Throws<SettingsValidationException>(() => Select("fr", "nl"));
        Assert.Throws<SettingsValidationException>(() => Select("en", "it"));
        Assert.Throws<SettingsValidationException>(() => Select("en", "en"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicationPairsFollowTheDomainRulesForEachContext(bool session)
    {
        var current = Inherited();
        foreach (var score in Enum.GetValues<PublicationMode>())
        foreach (var review in Enum.GetValues<PublicationMode>())
        {
            var pair = new PublicationRules(score, review);
            SettingsSnapshot ApplyPair() => SettingsResolver.Apply(current,
            [
                new(session ? SettingId.SessionScore : SettingId.StandaloneScore, new(Mode: score)),
                new(session ? SettingId.SessionReview : SettingId.StandaloneReview, new(Mode: review))
            ]);
            if (!pair.IsValid(session))
            {
                Assert.Throws<SettingsValidationException>(() => ApplyPair());
                continue;
            }
            var result = ApplyPair().Values;
            Assert.Equal(session ? pair : current.Values.Session, result.Session);
            Assert.Equal(session ? current.Values.Standalone : pair, result.Standalone);
        }
    }

    [Fact]
    public void WorkerLimitsConstrainOverridesAndAllowLargerPositiveDeploymentValues()
    {
        var defaults = SettingsBaseline.Default;
        var current = Inherited(defaults with
        {
            Values = defaults.Values with { PollingIntervalSeconds = 61, BatchSize = 101 }
        });
        var saved = SettingsResolver.Apply(current,
            [new(SettingId.PollingIntervalSeconds, new(Number: 60)), new(SettingId.BatchSize, new(Number: 100))]);
        Assert.Equal(60, saved.Values.PollingIntervalSeconds);
        Assert.Equal(100, saved.Values.BatchSize);
        var reset = SettingsResolver.Apply(saved,
            [new(SettingId.PollingIntervalSeconds, null), new(SettingId.BatchSize, null)]);
        Assert.Equal(61, reset.Values.PollingIntervalSeconds);
        Assert.Equal(101, reset.Values.BatchSize);
    }

    [Theory]
    [InlineData(SettingId.PassingPercentage, -1)]
    [InlineData(SettingId.PassingPercentage, 101)]
    [InlineData(SettingId.InCorrect, 1)]
    [InlineData(SettingId.NotAnswered, -2)]
    [InlineData(SettingId.ExpirationIfNotStarted, 0)]
    [InlineData(SettingId.ExpirationIfNotStarted, 315360001)]
    [InlineData(SettingId.ScheduledDelayMinutes, -1)]
    [InlineData(SettingId.PollingIntervalSeconds, 0)]
    [InlineData(SettingId.PollingIntervalSeconds, 61)]
    [InlineData(SettingId.BatchSize, 0)]
    [InlineData(SettingId.BatchSize, 101)]
    public void BothNewAndPersistedOverridesMustBeInRange(SettingId id, int value)
    {
        var current = Inherited();
        SettingValue invalid = new(Number: value);
        Assert.Throws<SettingsValidationException>(() => SettingsResolver.Apply(current, [new(id, invalid)]));
        Assert.Throws<SettingsValidationException>(() =>
            SettingsResolver.Resolve(current.Baseline, 1, current.Overrides.Add(id, invalid)));
    }

    [Fact]
    public void UnknownRepeatedOrMistypedChangesRejectTheWholeBatch()
    {
        var current = Inherited();
        const SettingId id = SettingId.PassingPercentage;
        SettingsChange valid = new(id, new(Number: 75));
        void Reject(SettingsChange invalid) => Assert.Throws<SettingsValidationException>(() =>
            SettingsResolver.Apply(current, [valid, invalid]));

        Reject(new((SettingId)999, new(Number: 5)));
        Reject(new(id, null));
        Reject(new(SettingId.BatchSize, new()));
        Reject(new(SettingId.BatchSize, new(Flag: true)));
        Reject(new(SettingId.BatchSize, new(Number: 5, Flag: false)));
        Reject(new(SettingId.SessionScore, new(Mode: (PublicationMode)999)));
        Assert.Empty(current.Overrides);
    }
}
