using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class LanguageConfigurationTests
{
    [Fact]
    public void ValidateAcceptsSupportedLanguageCodes()
    {
        var configuration = new LanguageConfiguration
        {
            DefaultPhraseLanguage = "en",
            EnabledLanguages = ["en", "nl", "fr", "de"]
        };

        configuration.Validate();
    }

    [Fact]
    public void ValidateRejectsUnsupportedLanguageCodes()
    {
        var configuration = new LanguageConfiguration
        {
            DefaultPhraseLanguage = "en",
            EnabledLanguages = ["xx"]
        };

        var exception = Assert.Throws<InvalidOperationException>(configuration.Validate);

        Assert.Contains("xx", exception.Message);
        Assert.Contains("unsupported language code", exception.Message);
    }

    [Fact]
    public void MissingEnabledListUsesTheDeploymentFallbackEvenWithAPhraseLanguage()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmailConfiguration:BaseUrl"] = "https://exam.example.invalid",
            ["EmailTrust:ApplicationOrigin"] = "https://exam.example.invalid",
            ["LanguageConfiguration:DefaultPhraseLanguage"] = "nl"
        }).Build();
        var baseline = DeploymentSettings.Create(configuration, HostingMode.All, new ServiceCollection());

        Assert.Equal(LanguageConfiguration.CreateDefault().EnabledLanguages, baseline.Values.EnabledLanguages);
        Assert.Equal("en", baseline.PhraseLanguage);
        Assert.Equal(SettingSource.Code, baseline.Sources[SettingId.EnabledLanguages]);
    }

    [Fact]
    public void NormalizedPhraseLanguageAndOrderAreCapturedIndependentlyOfMutableHostOptions()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmailConfiguration:BaseUrl"] = "https://exam.example.invalid",
            ["EmailTrust:ApplicationOrigin"] = "https://exam.example.invalid",
            ["LanguageConfiguration:DefaultPhraseLanguage"] = "en",
            ["LanguageConfiguration:EnabledLanguages:0"] = "fr",
            ["LanguageConfiguration:EnabledLanguages:1"] = "nl"
        }).Build();
        var services = new ServiceCollection();
        var baseline = DeploymentSettings.Create(configuration, HostingMode.Api, services);
        using var provider = services.BuildServiceProvider();
        var language = provider.GetRequiredService<LanguageConfiguration>();
        Assert.Equal("fr", language.DefaultPhraseLanguage);
        language.EnabledLanguages[0] = "de";
        language.SetDefaultPhraseLanguage("de");

        Assert.Equal("fr", baseline.PhraseLanguage);
        Assert.Equal(new[] { "fr", "nl" }, baseline.Values.EnabledLanguages);
    }

    [Fact]
    public void DuplicateLanguagesFailInheritedValidation()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmailConfiguration:BaseUrl"] = "https://exam.example.invalid",
            ["EmailTrust:ApplicationOrigin"] = "https://exam.example.invalid",
            ["LanguageConfiguration:EnabledLanguages:0"] = "fr",
            ["LanguageConfiguration:EnabledLanguages:1"] = "fr"
        }).Build();
        Assert.Throws<SettingsValidationException>(() =>
            DeploymentSettings.Create(configuration, HostingMode.All, new ServiceCollection()));
    }
}
