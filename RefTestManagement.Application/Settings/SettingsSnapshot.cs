using System.Collections.Immutable;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>Validated, immutable inputs for one operation. This model cannot carry integration secrets.</summary>
public sealed record SettingsValues(ImmutableArray<string> EnabledLanguages, ScoringRules Scoring,
    int ValiditySeconds, int DelayMinutes, int PollingIntervalSeconds, int BatchSize,
    PublicationRules Standalone, PublicationRules Session)
{
    public FeatureSelection Features { get; init; } = FeatureSelection.Defaults;

    public SettingValue Get(SettingId id) => id switch
    {
        SettingId.EnabledLanguages => new(Languages: EnabledLanguages),
        SettingId.PassingPercentage => new(Scoring.PassingPercentage),
        SettingId.InCorrect => new(Scoring.InCorrect),
        SettingId.NotAnswered => new(Scoring.NotAnswered),
        SettingId.NegativeScore => new(Flag: Scoring.NegativeScore),
        SettingId.PenalizeGuessingStrategy => new(Flag: Scoring.PenalizeGuessingStrategy),
        SettingId.ExpirationIfNotStarted => new(ValiditySeconds),
        SettingId.ScheduledDelayMinutes => new(DelayMinutes),
        SettingId.PollingIntervalSeconds => new(PollingIntervalSeconds),
        SettingId.BatchSize => new(BatchSize),
        SettingId.StandaloneScore => new(Mode: Standalone.Score),
        SettingId.StandaloneReview => new(Mode: Standalone.Review),
        SettingId.SessionScore => new(Mode: Session.Score),
        SettingId.SessionReview => new(Mode: Session.Review),
        _ when FeatureCatalog.IsFeature(id) => new(Flag: Features[id]),
        _ => throw new SettingsValidationException("UNKNOWN")
    };

    public ScoreConfiguration ToScoreConfiguration() => new()
    {
        PassingPercentage = Scoring.PassingPercentage, Correct = Scoring.Correct, InCorrect = Scoring.InCorrect,
        NotAnswered = Scoring.NotAnswered, NegativeScore = Scoring.NegativeScore,
        PenalizeGuessingStrategy = Scoring.PenalizeGuessingStrategy
    };
}

public sealed record SettingsBaseline(SettingsValues Values, string PhraseLanguage, ImmutableHashSet<SettingId> Locks,
    ImmutableArray<string> ExpectedHosts, ImmutableDictionary<SettingId, SettingSource> Sources,
    ImmutableDictionary<string, string> Statuses)
{
    public static SettingsBaseline Default { get; } = new(
        new(["en", "nl", "fr", "de"], new ScoreConfiguration().ToRules(), 604800, 0, 5, 10,
            RefTestPublicationDefaults.Rules(false), RefTestPublicationDefaults.Rules(true)),
        "en", [], ["All"], ImmutableDictionary<SettingId, SettingSource>.Empty, ImmutableDictionary<string, string>.Empty);
}

public sealed record SettingsSnapshot(SettingsBaseline Baseline, long Revision,
    ImmutableDictionary<SettingId, SettingValue> Overrides, SettingsValues Values)
{
    /// <summary>Last committed transition that invalidated earlier staff report requests.</summary>
    public long LastReportPauseRevision { get; init; }

    public SettingSource Source(SettingId id) => Baseline.Locks.Contains(id) ? SettingSource.Locked :
        Overrides.ContainsKey(id) ? SettingSource.Saved : Baseline.Sources.GetValueOrDefault(id, SettingSource.Code);
}
