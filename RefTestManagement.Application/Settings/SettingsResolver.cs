using System.Collections.Immutable;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

public static class SettingsResolver
{
    public static SettingsSnapshot Resolve(SettingsBaseline baseline, long revision,
        ImmutableDictionary<SettingId, SettingValue> overrides)
    {
        SettingsValidator.Validate(baseline.Values, baseline.PhraseLanguage);
        var values = baseline.Values;
        foreach (var (id, value) in overrides)
        {
            SettingsValidator.ValidateOverride(id, value);
            if (!baseline.Locks.Contains(id))
                values = WithValue(values, id, value);
        }

        // Apply the whole batch before checking dependent fields, so edit order cannot affect acceptance.
        SettingsValidator.Validate(values, baseline.PhraseLanguage);
        return new SettingsSnapshot(baseline, revision, overrides, values);
    }

    public static SettingsSnapshot Apply(SettingsSnapshot current, IEnumerable<SettingsChange> changes)
    {
        var pending = current.Overrides.ToBuilder();
        var seen = new HashSet<SettingId>();
        foreach (var change in changes)
        {
            var id = change.Id;
            _ = SettingCatalog.Get(id);
            if (!seen.Add(id))
                throw new SettingsValidationException("DUPLICATE", id);
            if (current.Baseline.Locks.Contains(id))
                throw new SettingsValidationException("LOCKED", id);
            if (change.Value is { } next)
                pending[id] = next;
            else
                pending.Remove(id);
        }
        if (seen.Count == 0)
            throw new SettingsValidationException("EMPTY");
        return Resolve(current.Baseline, current.Revision, pending.ToImmutable());
    }

    private static SettingsValues WithValue(SettingsValues v, SettingId id, SettingValue value) => id switch
    {
        SettingId.EnabledLanguages => v with { EnabledLanguages = value.Languages!.Value },
        SettingId.PassingPercentage => v with { Scoring = v.Scoring with { PassingPercentage = value.Number!.Value } },
        SettingId.InCorrect => v with { Scoring = v.Scoring with { InCorrect = value.Number!.Value } },
        SettingId.NotAnswered => v with { Scoring = v.Scoring with { NotAnswered = value.Number!.Value } },
        SettingId.NegativeScore => v with { Scoring = v.Scoring with { NegativeScore = value.Flag!.Value } },
        SettingId.PenalizeGuessingStrategy => v with { Scoring = v.Scoring with { PenalizeGuessingStrategy = value.Flag!.Value } },
        SettingId.ExpirationIfNotStarted => v with { ValiditySeconds = value.Number!.Value },
        SettingId.ScheduledDelayMinutes => v with { DelayMinutes = value.Number!.Value },
        SettingId.PollingIntervalSeconds => v with { PollingIntervalSeconds = value.Number!.Value },
        SettingId.BatchSize => v with { BatchSize = value.Number!.Value },
        SettingId.StandaloneScore => v with { Standalone = v.Standalone with { Score = value.Mode!.Value } },
        SettingId.StandaloneReview => v with { Standalone = v.Standalone with { Review = value.Mode!.Value } },
        SettingId.SessionScore => v with { Session = v.Session with { Score = value.Mode!.Value } },
        SettingId.SessionReview => v with { Session = v.Session with { Review = value.Mode!.Value } },
        _ when FeatureCatalog.IsFeature(id) => v with { Features = v.Features.With(id, value.Flag!.Value) },
        _ => throw new SettingsValidationException("UNKNOWN")
    };
}
