using System.Text;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class EmailDestinationHostingTests
{
    private const string App = "https://exam.example.invalid";
    private const string Local = "https://localhost:7039";
    private const string Base = "EmailConfiguration:BaseUrl";
    private const string Trust = "EmailTrust:ApplicationOrigin";

    private static IConfigurationBuilder Initial(string origin = App) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [Base] = origin,
            [Trust] = origin
        });

    [Theory]
    [InlineData(HostingMode.Api, "Production", "Azure")]
    [InlineData(HostingMode.Worker, "Testing", "Azure")]
    [InlineData(HostingMode.All, "Staging", "Local")]
    [InlineData(HostingMode.All, "Development", "Azure")]
    [InlineData(HostingMode.Worker, "Development", null)]
    [InlineData(HostingMode.Api, null, null)]
    public void StrictUnlessBothConditionsAreEstablished(HostingMode mode, string? name, string? provider)
    {
        var environment = name is null ? null : new TestEnvironment(name);
        var config = Initial(Local).Build();
        config["Hosting:Environment"] = "Development";
        var error = Assert.Throws<MailConfigurationException>(() =>
            DeploymentSettings.Create(config, mode, new ServiceCollection(), environment, provider));
        Assert.Equal(MailField.ApplicationOrigin, error.Field);
        DeploymentSettings.Create(Initial().Build(), mode, new ServiceCollection(), environment, provider);
    }

    [Fact]
    public void ValidatedSingletonIsStableAcrossReloads()
    {
        var configuration = Initial(Local).Build();
        var services = new ServiceCollection();
        DeploymentSettings.Create(configuration, HostingMode.All, services, new TestEnvironment("Development"), "Local");
        configuration[Base] = App;
        configuration[Trust] = App;
        configuration.Reload();
        using var provider = services.BuildServiceProvider();
        Assert.Equal(Local, provider.GetRequiredService<EmailConfiguration>().BaseUrl);
        var snapshot = provider.GetRequiredService<EmailDestinationPolicy>();
        Assert.Same(snapshot, provider.GetRequiredService<EmailDestinationPolicy>());
        Assert.Equal(Local, snapshot.Application.GetLeftPart(UriPartial.Authority));
        Assert.Null(snapshot.Logo);
    }

    [Theory]
    [InlineData("EmailConfiguration:LogoBaseUrl:0", MailField.LogoBaseUrl)]
    [InlineData("EmailConfiguration:BrevoApiUrl:child", MailField.BrevoApiUrl)]
    [InlineData("EmailConfiguration:BaseUrl:0", MailField.BaseUrl)]
    [InlineData("EmailTrust:ApplicationOrigin:0", MailField.ApplicationOrigin)]
    [InlineData("EmailTrust:LogoOrigin:0", MailField.LogoOrigin)]
    [InlineData("EmailTrust:Unknown", MailField.Trust)]
    [InlineData("EmailTrust", MailField.Trust)]
    [InlineData("EmailConfiguration", MailField.Trust)]
    public void RejectsMixedAndUnknownShapes(string key, MailField field)
    {
        var config = Initial().Build();
        config[key] = "marker";
        Refused(config, field, MailFailure.Invalid);
    }

    [Fact]
    public void ValidatesEachEffectiveOverrideAndNeverAcceptsCommandLineTrust()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            """{"EmailConfiguration":{"BaseUrl":"https://marker.invalid"}}"""));
        Refused(Initial().AddJsonStream(stream).Build(), MailField.BaseUrl, MailFailure.Unapproved);
        Refused(Initial().Add(new SyntheticEnvironment()).Build(), MailField.BaseUrl, MailFailure.Unapproved);
        Refused(Initial().AddCommandLine(["--" + Base + "=http://marker.invalid"]).Build(),
            MailField.BaseUrl, MailFailure.Invalid);
        Refused(Initial().AddCommandLine(["--" + Base + "=https://marker.invalid",
            "--" + Trust + "=https://marker.invalid"]).Build(), MailField.ApplicationOrigin, MailFailure.Conflict);
        Refused(Initial().AddCommandLine(["--EmailTrust:LogoOrigin=" + App]).Build(),
            MailField.LogoOrigin, MailFailure.Conflict);
        Refused(new ConfigurationBuilder().Build(), MailField.ApplicationOrigin, MailFailure.Required);
    }

    [Fact]
    public void ConflictingSingletonsAreRejectedBeforeRegistration()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new EmailConfiguration());
        Refused(Initial().Build(), MailField.Trust, MailFailure.Conflict, services);
        services.Clear();
        services.AddSingleton(EmailDestinationPolicy.Validate(App, null, "https://api.brevo.com/v3", App, null));
        Refused(Initial().Build(), MailField.Trust, MailFailure.Conflict, services);
    }

    private static void Refused(IConfiguration config, MailField field, MailFailure reason,
        IServiceCollection? services = null)
    {
        var failure = Assert.Throws<MailConfigurationException>(() =>
            DeploymentSettings.Create(config, HostingMode.All, services ?? new ServiceCollection()));
        Assert.Equal(field, failure.Field);
        Assert.Equal(reason, failure.Reason);
        Assert.DoesNotContain("marker", failure.Message);
    }

    private sealed class TestEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Synthetic";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class SyntheticEnvironment : EnvironmentVariablesConfigurationProvider, IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;
        public override void Load() => Set(Base, "https://marker.invalid");
    }
}
