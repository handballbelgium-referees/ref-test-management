using System.Collections.Immutable;
using System.Globalization;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;

namespace Handball.Belgium.RefTestManagement.Hosting.Configurations;

/// <summary>Bind the host options once and copy only the approved values into the inherited settings.</summary>
internal static class DeploymentSettings
{
    private const string LockedKeys = "ApplicationSettings:LockedKeys";
    private const string ExpectedHosts = "ApplicationSettings:ExpectedHosts";

    internal static SettingsBaseline Create(IConfiguration configuration, HostingMode mode, IServiceCollection services,
        IHostEnvironment? environment = null, string? hostingProvider = null)
    {
        var email = BindEmail(configuration, services, environment, hostingProvider);
        var score = services.AddValidatedConfiguration<ScoreConfiguration>(configuration, "ScoreConfiguration");
        var expiration = services.AddValidatedConfiguration<RefTestExpirationConfiguration>(
            configuration, "RefTestExpirationConfiguration");
        var jobs = services.AddValidatedConfiguration<BackgroundJobConfiguration>(
            configuration, "BackgroundJobConfiguration");

        // The deployment fallback is intentionally different from an empty selection in an editor.
        var language = configuration.GetSection("LanguageConfiguration").Get<LanguageConfiguration>();
        if (language?.EnabledLanguages is not { Length: > 0 })
            language = LanguageConfiguration.CreateDefault();
        language.Validate();
        if (!language.EnabledLanguages.Contains(language.DefaultPhraseLanguage))
            language.SetDefaultPhraseLanguage(language.EnabledLanguages[0]);
        services.AddSingleton(language);

        var values = new SettingsValues(
            [.. language.EnabledLanguages],
            new ScoringRules(score.PassingPercentage, score.Correct, score.InCorrect, score.NotAnswered,
                score.NegativeScore, score.PenalizeGuessingStrategy),
            (int)expiration.ExpirationIfNotStarted.TotalSeconds,
            email.ScheduledDelayMinutes, jobs.PollingIntervalSeconds, jobs.BatchSize,
            Publication(configuration, inSession: false), Publication(configuration, inSession: true))
        {
            Features = Features(configuration)
        };
        SettingsValidator.Validate(values, language.DefaultPhraseLanguage);

        var sources = SettingCatalog.All.Where(entry => entry.Id.HasValue)
            .ToImmutableDictionary(entry => entry.Id!.Value, entry => Source(configuration, entry));
        // Status-only entries never need to read a credential or copy an operator's raw configuration.
        var statuses = SettingCatalog.All.Where(entry => !entry.Id.HasValue)
            .ToImmutableDictionary(entry => entry.Key, entry => entry.Access == SettingAccess.Secret ? "unknown" : "external");
        return new SettingsBaseline(values, language.DefaultPhraseLanguage, Locks(configuration),
            Hosts(configuration, mode), sources, statuses);
    }

    private static EmailConfiguration BindEmail(IConfiguration config, IServiceCollection services,
        IHostEnvironment? environment, string? hostingProvider)
    {
        // The baseline and both HTTP clients must use the exact configuration we inspected.
        if (services.Any(d => d.ServiceType == typeof(EmailConfiguration) ||
                              d.ServiceType == typeof(EmailDestinationPolicy)))
            throw new MailConfigurationException(MailField.Trust, MailFailure.Conflict);

        var trust = config.GetSection("EmailTrust");
        if (trust.Value is not null || trust.GetChildren().Any(child =>
                !child.Key.Equals("ApplicationOrigin", StringComparison.OrdinalIgnoreCase) &&
                !child.Key.Equals("LogoOrigin", StringComparison.OrdinalIgnoreCase)))
            throw new MailConfigurationException(MailField.Trust, MailFailure.Invalid);

        var mail = config.GetSection("EmailConfiguration");
        if (mail.Value is not null)
            throw new MailConfigurationException(MailField.Trust, MailFailure.Invalid);
        foreach (var field in new[] { MailField.BaseUrl, MailField.LogoBaseUrl, MailField.BrevoApiUrl })
            Scalar(mail, field);

        var appOrigin = Scalar(trust, MailField.ApplicationOrigin);
        var logoOrigin = Scalar(trust, MailField.LogoOrigin);
        var local = environment?.IsDevelopment() == true &&
                    string.Equals(hostingProvider, "Local", StringComparison.OrdinalIgnoreCase);
        return services.AddValidatedConfiguration<EmailConfiguration>(config, mail.Key, email =>
        {
            var destinations = EmailDestinationPolicy.Validate(email.BaseUrl, email.LogoBaseUrl,
                email.BrevoApiUrl, appOrigin, logoOrigin, local);
            services.AddSingleton(destinations);
        });

        string? Scalar(IConfigurationSection parent, MailField field)
        {
            var section = parent.GetSection(field.ToString());
            if (section.GetChildren().Any() ||
                (section.Value is null && Provider(config, section.Path) is not null))
                throw new MailConfigurationException(field, MailFailure.Invalid);
            if (parent == trust && config is IConfigurationRoot root &&
                root.Providers.OfType<CommandLineConfigurationProvider>().Any(p => p.TryGet(section.Path, out _)))
                throw new MailConfigurationException(field, MailFailure.Conflict);
            return section.Value;
        }
    }

    private static FeatureSelection Features(IConfiguration configuration)
    {
        var section = configuration.GetSection("Features");
        if (section.Value != null)
            throw new InvalidOperationException("Features must contain individual feature settings.");

        var selection = FeatureSelection.Defaults;
        foreach (var child in section.GetChildren())
        {
            var feature = FeatureCatalog.All.FirstOrDefault(entry =>
                entry.Key.Equals(child.Path, StringComparison.OrdinalIgnoreCase));
            // Configuration can merge a scalar from one provider with children from another.
            // Reject both malformed trees and unknown keys without echoing any deployment input.
            var enabled = string.Equals(child.Value, "true", StringComparison.OrdinalIgnoreCase);
            if (feature is null || child.GetChildren().Any() ||
                (!enabled && !string.Equals(child.Value, "false", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Features must contain known switches with true or false values.");
            selection = selection.With(feature.Id, enabled);
        }
        return selection;
    }

    private static PublicationRules Publication(IConfiguration configuration, bool inSession)
    {
        var defaults = RefTestPublicationDefaults.Rules(inSession);
        return new PublicationRules(
            ReadMode(inSession ? SettingId.SessionScore : SettingId.StandaloneScore, defaults.Score),
            ReadMode(inSession ? SettingId.SessionReview : SettingId.StandaloneReview, defaults.Review));

        PublicationMode ReadMode(SettingId id, PublicationMode fallback)
        {
            var key = SettingCatalog.Get(id).Key;
            var section = configuration.GetSection(key);
            if (!section.Exists() && Provider(configuration, key) is null)
                return fallback;
            if (!section.GetChildren().Any() && TryName(section.Value, out PublicationMode value))
                return value;
            throw new InvalidOperationException($"{key} must name a publication mode.");
        }
    }

    private static ImmutableHashSet<SettingId> Locks(IConfiguration configuration)
    {
        var locks = ImmutableHashSet.CreateBuilder<SettingId>();
        foreach (var key in ReadList(configuration, LockedKeys) ?? [])
        {
            var entry = SettingCatalog.All.FirstOrDefault(item => item.Id is { } id &&
                (item.Key.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                 id.ToString().Equals(key, StringComparison.OrdinalIgnoreCase)));
            if (entry?.Id is not { } target || !locks.Add(target))
                throw new InvalidOperationException($"{LockedKeys} must contain distinct editable setting IDs.");
        }
        return locks.ToImmutable();
    }

    private static ImmutableArray<string> Hosts(IConfiguration configuration, HostingMode mode)
    {
        var supplied = ReadList(configuration, ExpectedHosts);
        if (supplied is null)
            return mode == HostingMode.All ? ["All"] : ["Api", "Worker"];

        var roles = new List<string>();
        foreach (var name in supplied)
        {
            if (!TryName(name, out HostingMode role))
                throw new InvalidOperationException($"{ExpectedHosts} accepts All, Api or Worker.");
            roles.Add(role.ToString());
        }
        if (mode == HostingMode.All
            ? roles.Count == 0 || roles.Any(role => role != "All")
            : roles.Contains("All") || !roles.Contains("Api") || !roles.Contains("Worker"))
            throw new InvalidOperationException($"{ExpectedHosts} must match the combined or split deployment.");
        return [.. roles.Order(StringComparer.Ordinal)];
    }

    // Enum.TryParse alone also accepts numbers and comma-separated combinations.
    private static bool TryName<T>(string? name, out T value) where T : struct, Enum =>
        Enum.TryParse(name, ignoreCase: true, out value) && Enum.IsDefined(value) &&
        string.Equals(name?.Trim(), value.ToString(), StringComparison.OrdinalIgnoreCase);

    private static string[]? ReadList(IConfiguration configuration, string key)
    {
        var section = configuration.GetSection(key);
        var entries = section.GetChildren().ToArray();
        if (entries.Length == 0 && section.Value is null && Provider(configuration, key) is null)
            return null;
        if (!string.IsNullOrEmpty(section.Value))
            throw new InvalidOperationException($"{key} must be an array.");

        // Configuration binding normally skips malformed elements, which could silently remove a lock.
        var result = new string[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Key != i.ToString(CultureInfo.InvariantCulture) || string.IsNullOrWhiteSpace(entry.Value) ||
                entry.GetChildren().Any())
                throw new InvalidOperationException($"{key} must be an indexed array of names.");
            result[i] = entry.Value.Trim();
        }
        return result;
    }

    private static SettingSource Source(IConfiguration configuration, SettingDefinition entry)
    {
        if (entry.Id != SettingId.EnabledLanguages)
            return Leaf(entry.Key);

        // Providers can each supply different indexes, even though languages are edited as a single value.
        var sources = configuration.GetSection(entry.Key).GetChildren()
            .Select(child => Leaf(child.Path)).Distinct().ToArray();
        return sources.Length switch { 0 => SettingSource.Code, 1 => sources[0], _ => SettingSource.Mixed };

        SettingSource Leaf(string key) => Provider(configuration, key) switch
        {
            EnvironmentVariablesConfigurationProvider => SettingSource.Environment,
            CommandLineConfigurationProvider => SettingSource.CommandLine,
            FileConfigurationProvider => SettingSource.File,
            null when configuration[key] is null => SettingSource.Code,
            _ => SettingSource.Deployment
        };
    }

    private static IConfigurationProvider? Provider(IConfiguration configuration, string key) =>
        (configuration as IConfigurationRoot)?.Providers.Reverse().FirstOrDefault(provider => provider.TryGet(key, out _));
}
