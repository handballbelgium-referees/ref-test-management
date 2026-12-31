using Handball.Belgium.RefTestManagement.Application.Services;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

public static class SettingsValidator
{
    // Startup accepts the deployment's original positive worker values. Only overrides have narrower limits.
    public static void Validate(SettingsValues values, string phraseLanguage)
    {
        ValidateLanguages(values.EnabledLanguages, phraseLanguage);
        if (values.Scoring.ValidationError() != null)
            throw new SettingsValidationException("SCORING", SettingId.PassingPercentage);
        if (!values.Standalone.IsValid(false))
            throw new SettingsValidationException("PUBLICATION", SettingId.StandaloneReview);
        if (!values.Session.IsValid(true))
            throw new SettingsValidationException("PUBLICATION", SettingId.SessionReview);
        if (values.ValiditySeconds is < 1 or > 315360000)
            throw new SettingsValidationException("RANGE", SettingId.ExpirationIfNotStarted);
        if (values.DelayMinutes < 0 || values.PollingIntervalSeconds < 1 || values.BatchSize < 1)
            throw new SettingsValidationException("RANGE");
        FeaturePolicy.Validate(values.Features);
    }

    private static void ValidateLanguages(System.Collections.Immutable.ImmutableArray<string> codes, string? phraseLanguage)
    {
        if (codes.IsDefaultOrEmpty || codes.Length > 4 || (phraseLanguage != null && !codes.Contains(phraseLanguage)) ||
            codes.Any(code => !LanguageConfiguration.IsSupported(code)) || codes.Distinct().Count() != codes.Length)
            throw new SettingsValidationException("LANGUAGES", SettingId.EnabledLanguages);
    }

    internal static void ValidateOverride(SettingId id, SettingValue? value)
    {
        var definition = SettingCatalog.Get(id);
        if (value is null || (value.Number.HasValue ? 1 : 0) + (value.Flag.HasValue ? 1 : 0)
            + (value.Mode.HasValue ? 1 : 0) + (value.Languages.HasValue ? 1 : 0) != 1)
            throw new SettingsValidationException("TYPE", id);
        switch (definition.Kind)
        {
            case SettingKind.Number when value.Number is { } number:
                if (number < definition.Minimum || number > definition.Maximum)
                    throw new SettingsValidationException("RANGE", id);
                break;
            case SettingKind.Boolean when value.Flag.HasValue:
                break;
            case SettingKind.Publication when value.Mode is { } mode && Enum.IsDefined(mode):
                break;
            case SettingKind.Languages when value.Languages is { } languages:
                // A lock may mask a saved selection from a deployment with a different phrase language.
                ValidateLanguages(languages, null);
                break;
            default:
                throw new SettingsValidationException("TYPE", id);
        }
    }
}
