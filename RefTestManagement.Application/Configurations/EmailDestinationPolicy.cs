using System.ComponentModel.DataAnnotations;

namespace Handball.Belgium.RefTestManagement.Application.Configurations;

public enum MailField { Trust, ApplicationOrigin, LogoOrigin, BaseUrl, LogoBaseUrl, BrevoApiUrl }
public enum MailFailure { Required, Invalid, Unapproved, Conflict }

/// <summary>Safe to map to operator feedback. Never retain the rejected value or parser exception.</summary>
public sealed class MailConfigurationException(MailField field, MailFailure reason)
    : ValidationException($"Mail configuration rejected ({field}, {reason}).")
{
    public MailField Field { get; } = field;
    public MailFailure Reason { get; } = reason;
}

/// <summary>
/// Immutable destinations shared by all senders and renderers. Review a proposed change with
/// the same factory used at startup, supplying the approvals separately from the candidate.
/// </summary>
public sealed class EmailDestinationPolicy
{
    private EmailDestinationPolicy(Uri application, Uri? logo)
    {
        Application = application;
        Logo = logo;
    }

    public Uri Application { get; }
    /// <summary>A null target selects the packaged logo in isolated local development.</summary>
    public Uri? Logo { get; }
    public Uri Send { get; } = new("https://api.brevo.com/v3/smtp/email");

    public static EmailDestinationPolicy Validate(string? baseUrl, string? logoBaseUrl, string? brevoApiUrl,
        string? applicationOrigin, string? logoOrigin, bool localDevelopment = false)
    {
        var approved = Origin(applicationOrigin, MailField.ApplicationOrigin, localDevelopment);
        var application = Origin(baseUrl, MailField.BaseUrl, localDevelopment);
        if (application != approved)
            throw new MailConfigurationException(MailField.BaseUrl, MailFailure.Unapproved);

        var local = localDevelopment && application.IsLoopback;
        var approvedLogo = string.IsNullOrEmpty(logoOrigin)
            ? application : Origin(logoOrigin, MailField.LogoOrigin, local);
        var logo = string.IsNullOrEmpty(logoBaseUrl)
            ? application : Origin(logoBaseUrl, MailField.LogoBaseUrl, local);
        if (logo != application && logo != approvedLogo)
            throw new MailConfigurationException(MailField.LogoBaseUrl, MailFailure.Unapproved);

        if (string.IsNullOrEmpty(brevoApiUrl))
            throw new MailConfigurationException(MailField.BrevoApiUrl, MailFailure.Required);
        if (brevoApiUrl.Length > 512 || !(brevoApiUrl.EndsWith("/v3", StringComparison.Ordinal) ||
                                        brevoApiUrl.EndsWith("/v3/", StringComparison.Ordinal)))
            throw new MailConfigurationException(MailField.BrevoApiUrl, MailFailure.Invalid);
        var provider = Origin(brevoApiUrl[..brevoApiUrl.LastIndexOf("/v3", StringComparison.Ordinal)],
            MailField.BrevoApiUrl, false, allowSlash: false);
        if (provider.AbsoluteUri != "https://api.brevo.com/")
            throw new MailConfigurationException(MailField.BrevoApiUrl, MailFailure.Unapproved);

        return new EmailDestinationPolicy(application,
            local && string.IsNullOrEmpty(logoBaseUrl) ? null : new Uri(logo, "RefTest-logo.png"));
    }

    private static Uri Origin(string? raw, MailField field, bool allowLoopback, bool allowSlash = true)
    {
        if (string.IsNullOrEmpty(raw))
            throw new MailConfigurationException(field, MailFailure.Required);

        // Only accept the original authority spelling. Uri alone normalizes aliases, dot
        // segments and empty delimiters before exposing its parsed properties.
        if (raw.Length > 512 || raw.Any(c => c is < '!' or > '~') ||
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new MailConfigurationException(field, MailFailure.Invalid);

        var authority = raw[8..];
        if (allowSlash && authority.EndsWith('/'))
            authority = authority[..^1];
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Port is < 1 or > 65535 || uri.AbsolutePath != "/" || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 ||
            !(authority.Equals(uri.Authority, StringComparison.OrdinalIgnoreCase) ||
              (uri.IsDefaultPort && authority.Equals(uri.Host + ":443", StringComparison.OrdinalIgnoreCase))))
            throw new MailConfigurationException(field, MailFailure.Invalid);

        if (uri.IsLoopback)
        {
            if (!allowLoopback || uri.Host is not ("localhost" or "127.0.0.1" or "[::1]"))
                throw new MailConfigurationException(field, MailFailure.Invalid);
        }
        else if (!PublicName(uri))
            throw new MailConfigurationException(field, MailFailure.Invalid);

        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }

    private static bool PublicName(Uri uri)
    {
        if (uri.HostNameType != UriHostNameType.Dns || uri.Host.Length > 253)
            return false;
        var labels = uri.Host.Split('.');
        return labels.Length > 1 && labels[^1] is not ("localhost" or "local" or "internal" or "localdomain")
            && !(labels[^2] == "home" && labels[^1] == "arpa")
            && labels[^1].Any(char.IsAsciiLetter)
            && labels.All(label => label.Length is > 0 and <= 63 &&
                label[0] != '-' && label[^1] != '-' && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }
}
