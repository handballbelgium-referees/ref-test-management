using Handball.Belgium.RefTestManagement.Application.Configurations;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class EmailDestinationPolicyTests
{
    private const string App = "https://exam.example.invalid";
    private const string Logo = "https://logo.example.invalid";
    private const string Provider = "https://api.brevo.com/v3";

    [Fact]
    public void DefaultsNeedExplicitApprovalAndAnyReviewedChangeGetsTheSameChecks()
    {
        var defaults = new EmailConfiguration();
        Assert.Empty(defaults.BaseUrl);
        Assert.Equal(Provider, defaults.BrevoApiUrl);
        Reject(MailField.ApplicationOrigin, MailFailure.Required, null);
        Reject(MailField.BaseUrl, MailFailure.Required, "");
        Reject(MailField.BrevoApiUrl, MailFailure.Required, "");
        var current = EmailDestinationPolicy.Validate(App, null, Provider, App, null);
        Assert.Equal(App + "/RefTest-logo.png", current.Logo?.AbsoluteUri);
        Reject(MailField.BaseUrl, MailFailure.Unapproved, Logo);
        Assert.Equal(App + "/", current.Application.AbsoluteUri);
        Assert.Equal(Provider + "/smtp/email", current.Send.AbsoluteUri);
        Assert.DoesNotContain("https", current.ToString()!);
    }

    [Fact]
    public void CanonicalPortsAndApprovedLogoAreIndependent()
    {
        var policy = EmailDestinationPolicy.Validate("HTTPS://EXAM.EXAMPLE.INVALID:443/", Logo + ":8443",
            "HTTPS://API.BREVO.COM:443/v3/", App, Logo + ":8443/");
        Assert.Equal(App + "/", policy.Application.AbsoluteUri);
        Assert.Equal(Logo + ":8443/RefTest-logo.png", policy.Logo?.AbsoluteUri);
        Assert.Equal(Provider + "/smtp/email", policy.Send.AbsoluteUri);
        Assert.Equal(App + "/RefTest-logo.png",
            EmailDestinationPolicy.Validate(App, "", Provider, App, Logo).Logo?.AbsoluteUri);
        Reject(MailField.LogoBaseUrl, MailFailure.Unapproved, Logo);
        Reject(MailField.BaseUrl, MailFailure.Unapproved, App + ":8443");
        Reject(MailField.BaseUrl, MailFailure.Unapproved, App + ".other.invalid");
        Reject(MailField.BrevoApiUrl, MailFailure.Unapproved, Provider.Replace(".com", ".com.other.invalid"));
        Reject(MailField.BrevoApiUrl, MailFailure.Unapproved, "https://api.brevo.com:444/v3");
    }

    [Theory]
    [InlineData("http://marker.invalid")]
    [InlineData("marker.invalid")]
    [InlineData("//marker.invalid")]
    [InlineData("https://marker.invalid/extra")]
    [InlineData("https://marker.invalid/../")]
    [InlineData("https://marker.invalid//")]
    [InlineData("https://marker.invalid/%2e%2e")]
    [InlineData("https://marker.invalid?")]
    [InlineData("https://marker.invalid#")]
    [InlineData("https://marker.invalid?query")]
    [InlineData("https://marker.invalid#fragment")]
    [InlineData("https://marker.invalid\\")]
    [InlineData("https://@marker.invalid")]
    [InlineData("https://marker.invalid@other.invalid")]
    [InlineData("https://marker%2einvalid")]
    [InlineData("https://*.marker.invalid")]
    [InlineData("https://márker.invalid")]
    [InlineData("https://marker.invalid.")]
    [InlineData("https://marker_.invalid")]
    [InlineData("https://marker.invalid:")]
    [InlineData("https://marker.invalid:0")]
    [InlineData("https://marker.invalid:00443")]
    [InlineData("https://marker.invalid:+443")]
    [InlineData("https://marker.invalid:65536")]
    [InlineData("https://marker.invalid\n")]
    [InlineData(" https://marker.invalid")]
    [InlineData(" ")]
    [InlineData("https://marker")]
    [InlineData("https://marker.localhost")]
    [InlineData("https://marker.internal")]
    [InlineData("https://home.arpa")]
    [InlineData("https://marker.home.arpa")]
    [InlineData("https://10.0.0.1")]
    [InlineData("https://[::1]")]
    [InlineData("https://localhost")]
    [InlineData("https://127.0.0.1")]
    public void RejectsMalformedAndPrivateOriginsEvenWhenUnused(string value)
    {
        foreach (var field in new[] { MailField.ApplicationOrigin, MailField.BaseUrl,
                     MailField.LogoOrigin, MailField.LogoBaseUrl })
            Reject(field, MailFailure.Invalid, value);
        Reject(MailField.BrevoApiUrl, MailFailure.Invalid, value + "/v3");
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/V3")]
    [InlineData("//v3")]
    [InlineData("/v3//")]
    [InlineData("/v3/smtp/email")]
    [InlineData("/v3?")]
    [InlineData("/v3#")]
    [InlineData("/v3/../v3")]
    public void OnlyOneExactProviderPathIsAccepted(string path) =>
        Reject(MailField.BrevoApiUrl, MailFailure.Invalid, "https://api.brevo.com" + path);

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    public void LocalPolicyRequiresMatchingApprovalAndNeverChangesProvider(string name)
    {
        var local = $"https://{name}:7039";
        var policy = EmailDestinationPolicy.Validate(local, "", Provider, local, "", true);
        Assert.Null(policy.Logo);
        Assert.Equal(Provider + "/smtp/email", policy.Send.AbsoluteUri);
        Assert.NotNull(EmailDestinationPolicy.Validate(local, Logo, Provider, local, Logo, true).Logo);
        var mismatch = Assert.Throws<MailConfigurationException>(() =>
            EmailDestinationPolicy.Validate(local, null, Provider, $"https://{name}:7040", null, true));
        Assert.Equal(MailField.BaseUrl, mismatch.Field);
        Assert.Equal(MailFailure.Unapproved, mismatch.Reason);
        Assert.Throws<MailConfigurationException>(() =>
            EmailDestinationPolicy.Validate(App, local, Provider, App, local, true));
        Assert.Throws<MailConfigurationException>(() =>
            EmailDestinationPolicy.Validate(local, null, local + "/v3", local, "", true));
    }

    [Fact]
    public void DevelopmentDoesNotAcceptAliasesOrUnboundedInput()
    {
        foreach (var host in new[] { "127.1", "127.0.0.2", "0177.0.0.1", "2130706433", "0x7f000001",
                     "[::ffff:127.0.0.1]", "[0:0:0:0:0:0:0:1]", "localhost.", new string('x', 520) })
        {
            var url = "https://" + host;
            Assert.Throws<MailConfigurationException>(() =>
                EmailDestinationPolicy.Validate(url, null, Provider, url, null, true));
        }
    }

    private static void Reject(MailField field, MailFailure reason, string? candidate)
    {
        var failure = Assert.Throws<MailConfigurationException>(() => EmailDestinationPolicy.Validate(
            field == MailField.BaseUrl ? candidate : App, field == MailField.LogoBaseUrl ? candidate : null,
            field == MailField.BrevoApiUrl ? candidate : Provider, field == MailField.ApplicationOrigin ? candidate : App,
            field == MailField.LogoOrigin ? candidate : null));
        Assert.Equal(field, failure.Field);
        Assert.Equal(reason, failure.Reason);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain("marker", failure.Message);
        Assert.DoesNotContain("https", failure.Message);
    }
}
