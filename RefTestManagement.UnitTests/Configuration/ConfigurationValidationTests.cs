using Handball.Belgium.RefTestManagement.Api.Configurations;
using Handball.Belgium.RefTestManagement.Hosting.Configurations;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// Startup must reject an out-of-range setting instead of letting a service run with it, and the
/// shipped defaults must pass.
/// </summary>
public sealed class ConfigurationValidationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailConfiguration:BaseUrl"] = "https://exam.example.invalid",
                ["EmailTrust:ApplicationOrigin"] = "https://exam.example.invalid",
            })
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    [Fact]
    public void DefaultsPassValidationAndAreRegistered()
    {
        var services = new ServiceCollection();
        var empty = Config();

        services.AddValidatedConfiguration<BackgroundJobConfiguration>(empty, "BackgroundJobConfiguration");
        services.AddValidatedConfiguration<EmailConfiguration>(empty, "EmailConfiguration");
        services.AddValidatedConfiguration<GraphQlLimitsConfiguration>(empty, "GraphQlLimitsConfiguration");
        services.AddValidatedConfiguration<PrivacyChallengeConfiguration>(empty, "PrivacyChallengeConfiguration");
        services.AddValidatedConfiguration<StateConfiguration>(
            empty, "State", c => c.Validate(new RedisConfiguration(), new PrivacyChallengeConfiguration()));
        services.AddValidatedConfiguration<RedisConfiguration>(empty, "RedisConfiguration", c => c.Validate());
        services.AddValidatedConfiguration<PrivacyConfiguration>(empty, "PrivacyConfiguration", c => c.Validate());
        services.AddValidatedConfiguration<ReportConfiguration>(empty, "ReportConfiguration");
        services.AddValidatedConfiguration<ScoreConfiguration>(empty, "ScoreConfiguration");
        services.AddValidatedConfiguration<RefTestExpirationConfiguration>(empty, "RefTestExpirationConfiguration");
        services.AddValidatedConfiguration<ForwardedHeadersConfiguration>(empty, "ForwardedHeadersConfiguration");

        using var provider = services.BuildServiceProvider();
        Assert.Equal(3, provider.GetRequiredService<BackgroundJobConfiguration>().MaxAttempts);
    }

    [Fact]
    public void BoundValuesAreReturnedAndRegistered()
    {
        var services = new ServiceCollection();

        var value = services.AddValidatedConfiguration<BackgroundJobConfiguration>(
            Config(("BackgroundJobConfiguration:MaxAttempts", "5")), "BackgroundJobConfiguration");

        using var provider = services.BuildServiceProvider();
        Assert.Equal(5, value.MaxAttempts);
        Assert.Same(value, provider.GetRequiredService<BackgroundJobConfiguration>());
    }

    [Theory]
    [InlineData("BackgroundJobConfiguration:MaxAttempts", "0")]
    [InlineData("BackgroundJobConfiguration:PollingIntervalSeconds", "0")]
    [InlineData("BackgroundJobConfiguration:RetainFailedJobsDays", "-1")]
    public void InvalidBackgroundJobSettingsFailNamingTheSection(string key, string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddValidatedConfiguration<BackgroundJobConfiguration>(
                Config((key, value)), "BackgroundJobConfiguration"));

        Assert.StartsWith("BackgroundJobConfiguration", ex.Message);
    }

    [Theory]
    [InlineData("PrivacyChallengeKeyLifetimeHours", "0")]
    [InlineData("PrivacyChallengeKeyLifetimeHours", "169")]
    [InlineData("RateLimitWindowSeconds", "0")]
    [InlineData("RequestRateLimitPermitLimit", "0")]
    [InlineData("ConfirmationRateLimitPermitLimit", "0")]
    [InlineData("CleanupIntervalMinutes", "0")]
    public void InvalidPrivacyChallengeSettingsFail(string property, string value)
    {
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddValidatedConfiguration<PrivacyChallengeConfiguration>(
                Config(($"PrivacyChallengeConfiguration:{property}", value)), "PrivacyChallengeConfiguration"));
    }

    [Theory]
    [InlineData("ScoreConfiguration", "PassingPercentage", "101")]
    [InlineData("GraphQlLimitsConfiguration", "RateLimitPermitLimit", "0")]
    [InlineData("RefTestExpirationConfiguration", "ExpirationIfNotStarted", "00:00:00")]
    [InlineData("ForwardedHeadersConfiguration", "ForwardLimit", "0")]
    public void OtherOutOfRangeSettingsFail(string section, string property, string value)
    {
        var configuration = Config(($"{section}:{property}", value));
        var services = new ServiceCollection();

        Action register = section switch
        {
            "ScoreConfiguration" => () => services.AddValidatedConfiguration<ScoreConfiguration>(configuration, section),
            "GraphQlLimitsConfiguration" => () => services.AddValidatedConfiguration<GraphQlLimitsConfiguration>(configuration, section),
            "RefTestExpirationConfiguration" => () => services.AddValidatedConfiguration<RefTestExpirationConfiguration>(configuration, section),
            _ => () => services.AddValidatedConfiguration<ForwardedHeadersConfiguration>(configuration, section)
        };

        Assert.Throws<InvalidOperationException>(register);
    }

    [Fact]
    public void TheCustomValidatorRunsAfterTheAnnotations()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddValidatedConfiguration<PrivacyConfiguration>(
                Config(("PrivacyConfiguration:RetentionYears", "4")), "PrivacyConfiguration", c => c.Validate()));
    }

    [Fact]
    public void NormalHostingCapturesOneSafeBaselineWithoutChangingCodeDefaults()
    {
        var configuration = Config(("DatabaseProvider", "SQLite"),
            ("ConnectionStrings:RefTestManagement", "Data Source=:memory:"),
            ("EmailConfiguration:BrevoApiKey", "synthetic-marker"),
            ("ReportConfiguration:RecipientEmails:0", "synthetic-marker"));
        var services = new ServiceCollection();
        services.AddRefTestManagementHosting(configuration, HostingMode.All);
        configuration["ScoreConfiguration:PassingPercentage"] = "51";
        using var provider = services.BuildServiceProvider();
        var baseline = provider.GetRequiredService<SettingsBaseline>();

        Assert.Same(baseline, provider.GetRequiredService<SettingsBaseline>());
        Assert.Equal(80, baseline.Values.Scoring.PassingPercentage);
        Assert.Equal(RefTestPublicationDefaults.Rules(false), baseline.Values.Standalone);
        Assert.Equal(RefTestPublicationDefaults.Rules(true), baseline.Values.Session);
        Assert.Empty(baseline.Locks);
        Assert.Equal("All", Assert.Single(baseline.ExpectedHosts));
        Assert.Equal(62, baseline.Sources.Count);
        Assert.All(FeatureCatalog.All, feature =>
            Assert.Equal(feature.DefaultEnabled, baseline.Values.Features[feature.Id]));
        Assert.All(baseline.Sources.Values, source => Assert.Equal(SettingSource.Code, source));
        Assert.Equal("unknown", baseline.Statuses["EmailConfiguration:BrevoApiKey"]);
        Assert.Equal("external", baseline.Statuses["ReportConfiguration:RecipientEmails"]);
        Assert.DoesNotContain("synthetic-marker", System.Text.Json.JsonSerializer.Serialize(baseline));
    }

    [Theory]
    [InlineData(SettingId.FeatureTemplates, "Features:Templates")]
    [InlineData(SettingId.FeatureManageParticipantGroups, "Features:ManageParticipantGroups")]
    [InlineData(SettingId.FeatureImportParticipantGroups, "Features:ImportParticipantGroups")]
    public void OptInDeploymentLocksApplyToBothHostsAndRejectSavedChanges(SettingId key, string path)
    {
        var configuration = Config((path, "true"), ("ApplicationSettings:LockedKeys:0", path));
        var api = DeploymentSettings.Create(configuration, HostingMode.Api, new ServiceCollection());
        var worker = DeploymentSettings.Create(configuration, HostingMode.Worker, new ServiceCollection());
        Assert.Equal(SettingsHostStatus.Marker(api), SettingsHostStatus.Marker(worker));
        var pinned = System.Collections.Immutable.ImmutableDictionary<SettingId, SettingValue>.Empty
            .Add(key, new(Flag: false));
        foreach (var host in new[] { api, worker })
        {
            Assert.Equal(SettingSource.Deployment, host.Sources[key]);
            var current = SettingsResolver.Resolve(host, 1, pinned);
            Assert.True(current.Values.Features.Available(key));
            var unlocked = SettingsResolver.Resolve(host with { Locks = host.Locks.Remove(key) }, 1, pinned);
            Assert.False(unlocked.Values.Features.Available(key));
            Assert.True(SettingsResolver.Apply(unlocked, [new(key, null)]).Values.Features.Available(key));
            Assert.Equal("LOCKED", Assert.Throws<SettingsValidationException>(() =>
                SettingsResolver.Apply(current, [new(key, null)])).Code);
        }
    }

    [Fact]
    public void SplitHostsInheritTheSameFeaturesAndLockTheSameKey()
    {
        var configuration = Config(("features:createSessions", "FALSE"),
            ("Features:RequestReports", "true"),
            ("ApplicationSettings:LockedKeys:0", "Features:CreateSessions"));
        var api = DeploymentSettings.Create(configuration, HostingMode.Api, new ServiceCollection());
        var worker = DeploymentSettings.Create(configuration, HostingMode.Worker, new ServiceCollection());
        Assert.Equal(SettingsHostStatus.Marker(api), SettingsHostStatus.Marker(worker));
        Assert.False(api.Values.Features[SettingId.FeatureCreateSessions]);
        Assert.True(api.Values.Features[SettingId.FeatureAddSessionEntries]);
        Assert.Equal(SettingId.FeatureCreateSessions, Assert.Single(api.Locks));
        Assert.Equal(SettingSource.Deployment, api.Sources[SettingId.FeatureCreateSessions]);
        Assert.Equal(SettingSource.Deployment, api.Sources[SettingId.FeatureRequestReports]);
        Assert.Equal(SettingSource.Code, api.Sources[SettingId.FeatureAddSessionEntries]);
    }

    [Theory]
    [InlineData("Features", "true")]
    [InlineData("Features:CreateSesions", "false")]
    [InlineData("Features:CreateSessions", "")]
    [InlineData("Features:CreateSessions", " ")]
    [InlineData("Features:CreateSessions", "0")]
    [InlineData("Features:CreateSessions", "synthetic-marker")]
    [InlineData("Features:CreateSessions:child", "true")]
    [InlineData("Features:0", "true")]
    public void DeploymentRejectsMalformedFeaturesWithoutEchoingInput(string path, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            DeploymentSettings.Create(Config((path, value)), HostingMode.All, new ServiceCollection()));
        Assert.StartsWith("Features", error.Message);
        Assert.DoesNotContain("synthetic-marker", error.Message);
        Assert.DoesNotContain("CreateSesions", error.Message);
    }

    [Fact]
    public void DeploymentRejectsConflictingReportSettingsAndMixedScalarAndChildren()
    {
        var invalid = Config(("Features:ReportPdf", "false"), ("Features:ReportExcel", "false"));
        Assert.Throws<SettingsValidationException>(() =>
            DeploymentSettings.Create(invalid, HostingMode.Worker, new ServiceCollection()));
        var mixed = new ConfigurationBuilder().AddConfiguration(Config(("Features:ReportPdf:0", "true")))
            .AddCommandLine(["--Features:ReportPdf=false"]).Build();
        Assert.Throws<InvalidOperationException>(() =>
            DeploymentSettings.Create(mixed, HostingMode.Api, new ServiceCollection()));
    }

    [Fact]
    public void DeploymentBindsPublicationRulesAndPreservesPositiveWorkerOptionsBeyondEditorLimits()
    {
        var configuration = Config(
            ("PublicationDefaults:Standalone:Score", "Manual"),
            ("PublicationDefaults:Standalone:Review", "manual"),
            ("PublicationDefaults:Session:Score", "SessionClose"),
            ("PublicationDefaults:Session:Review", "Manual"),
            ("BackgroundJobConfiguration:BatchSize", "101"),
            ("BackgroundJobConfiguration:PollingIntervalSeconds", "61"),
            ("RefTestExpirationConfiguration:ExpirationIfNotStarted", "2.01:02:03"),
            ("EmailConfiguration:ScheduledDelayMinutes", "7"),
            ("ApplicationSettings:LockedKeys:0", " publicationdefaults:SESSION:Review "),
            ("ApplicationSettings:LockedKeys:1", "batchSize"));
        var baseline = DeploymentSettings.Create(configuration, HostingMode.Api, new ServiceCollection());

        Assert.Equal(new PublicationRules(PublicationMode.Manual, PublicationMode.Manual), baseline.Values.Standalone);
        Assert.Equal(new PublicationRules(PublicationMode.SessionClose, PublicationMode.Manual), baseline.Values.Session);
        Assert.Equal(101, baseline.Values.BatchSize);
        Assert.Equal(61, baseline.Values.PollingIntervalSeconds);
        Assert.Equal(176523, baseline.Values.ValiditySeconds);
        Assert.Equal(7, baseline.Values.DelayMinutes);
        Assert.True(baseline.Locks.SetEquals([SettingId.SessionReview, SettingId.BatchSize]));
        Assert.Equal(new[] { "Api", "Worker" }, baseline.ExpectedHosts);
    }

    [Fact]
    public void SourceLabelsFollowProviderOrderAndAnEnvironmentValueDoesNotImplyALock()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailConfiguration:BaseUrl"] = "https://exam.example.invalid",
                ["EmailTrust:ApplicationOrigin"] = "https://exam.example.invalid",
                ["ScoreConfiguration:PassingPercentage"] = "70",
                ["LanguageConfiguration:EnabledLanguages:0"] = "nl",
                ["LanguageConfiguration:EnabledLanguages:1"] = "en",
                ["BackgroundJobConfiguration:BatchSize"] = "22"
            })
            .Add(new SyntheticEnvironment())
            .AddCommandLine(["--EmailConfiguration:ScheduledDelayMinutes=10"])
            .Build();
        var baseline = DeploymentSettings.Create(configuration, HostingMode.Worker, new ServiceCollection());

        Assert.Empty(baseline.Locks);
        Assert.Equal(65, baseline.Values.Scoring.PassingPercentage);
        Assert.Equal(10, baseline.Values.DelayMinutes);
        Assert.Equal(new[] { "fr", "en" }, baseline.Values.EnabledLanguages);
        Assert.Equal(SettingSource.Mixed, baseline.Sources[SettingId.EnabledLanguages]);
        Assert.Equal(SettingSource.Environment, baseline.Sources[SettingId.PassingPercentage]);
        Assert.Equal(SettingSource.Environment, baseline.Sources[SettingId.FeatureCustomScoring]);
        Assert.False(baseline.Values.Features[SettingId.FeatureCustomScoring]);
        Assert.Equal(SettingSource.CommandLine, baseline.Sources[SettingId.ScheduledDelayMinutes]);
        Assert.Equal(SettingSource.Deployment, baseline.Sources[SettingId.BatchSize]);
        Assert.Equal(SettingSource.Code, baseline.Sources[SettingId.StandaloneReview]);
        Assert.Equal(new[] { "Api", "Worker" }, baseline.ExpectedHosts);
    }

    // Supply only synthetic values and never access the test process's environment.
    private sealed class SyntheticEnvironment : EnvironmentVariablesConfigurationProvider, IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public override void Load()
        {
            Set("ScoreConfiguration:PassingPercentage", "65");
            Set("Features:CustomScoring", "false");
            Set("LanguageConfiguration:EnabledLanguages:0", "fr");
            Set("EmailConfiguration:ScheduledDelayMinutes", "11");
        }
    }

    [Theory]
    [InlineData("Standalone:Score", "SessionClose")]
    [InlineData("Standalone:Review", "Unknown")]
    [InlineData("Session:Review", "Immediate")]
    [InlineData("Session:Score", "1")]
    [InlineData("Session:Score", "Immediate,Manual")]
    [InlineData("Session:Score", "")]
    public void InvalidDeploymentPublicationDefaultsFailStartup(string path, string value)
    {
        var configuration = Config(($"PublicationDefaults:{path}", value));
        Assert.ThrowsAny<InvalidOperationException>(() =>
            DeploymentSettings.Create(configuration, HostingMode.All, new ServiceCollection()));
    }

    [Theory]
    [InlineData("ScoreConfiguration")]
    [InlineData("ScoreConfiguration:*")]
    [InlineData("ScoreConfiguration:Correct")]
    [InlineData("LanguageConfiguration:EnabledLanguages:0")]
    [InlineData("EmailConfiguration:BrevoApiKey")]
    [InlineData("Unknown")]
    [InlineData("1")]
    [InlineData(" ")]
    [InlineData(" passingpercentage ")]
    public void LocksRejectUnknownGroupedExternalOrDuplicateIds(string invalid)
    {
        var configuration = Config(("ApplicationSettings:LockedKeys:0", "ScoreConfiguration:PassingPercentage"),
            ("ApplicationSettings:LockedKeys:1", invalid));
        var exception = Assert.Throws<InvalidOperationException>(() =>
            DeploymentSettings.Create(configuration, HostingMode.All, new ServiceCollection()));
        Assert.StartsWith("ApplicationSettings:LockedKeys", exception.Message);
    }

    [Fact]
    public void SplitInventoryPreservesRepeatedInstancesAndNormalizesRoleOrder()
    {
        var configuration = Config(("ApplicationSettings:ExpectedHosts:0", " worker "),
            ("ApplicationSettings:ExpectedHosts:1", "api"),
            ("ApplicationSettings:ExpectedHosts:2", "Worker"));
        var baseline = DeploymentSettings.Create(configuration, HostingMode.Worker, new ServiceCollection());
        Assert.Equal(new[] { "Api", "Worker", "Worker" }, baseline.ExpectedHosts);
    }

    [Theory]
    [InlineData("LockedKeys", "BatchSize", HostingMode.All)]
    [InlineData("LockedKeys:2", "BatchSize", HostingMode.All)]
    [InlineData("LockedKeys:0:child", "BatchSize", HostingMode.All)]
    [InlineData("ExpectedHosts:0", "1", HostingMode.All)]
    [InlineData("ExpectedHosts:0", "Unknown", HostingMode.Api)]
    [InlineData("ExpectedHosts:0", "Api", HostingMode.Api)]
    [InlineData("ExpectedHosts:0", "Worker", HostingMode.All)]
    [InlineData("ExpectedHosts:0", "All", HostingMode.Worker)]
    [InlineData("ExpectedHosts", "", HostingMode.All)]
    public void DeploymentArraysMustContainValidNamesAndMatchTopology(string key, string value, HostingMode mode)
    {
        var configuration = Config(($"ApplicationSettings:{key}", value));
        Assert.Throws<InvalidOperationException>(() =>
            DeploymentSettings.Create(configuration, mode, new ServiceCollection()));
    }
}
