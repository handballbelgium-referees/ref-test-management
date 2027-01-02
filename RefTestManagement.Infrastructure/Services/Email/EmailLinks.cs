using Handball.Belgium.RefTestManagement.Application.Configurations;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

/// <summary>Only fixed application routes can carry participant credentials.</summary>
internal sealed class EmailLinks(EmailDestinationPolicy destinations)
{
    internal const string ApprovalPath = "/ref-tests?status=PENDING_APPROVAL";
    internal string ApplicationOrigin { get; } = destinations.Application.GetLeftPart(UriPartial.Authority);

    internal string Invitation(string language, string token) =>
        Participant("/ref-test", language, token);

    internal string Export(string language, string challenge) =>
        Participant("/privacy/export-confirmation", language, challenge);

    internal string Withdrawal(string language, string challenge) =>
        Participant("/privacy/withdrawal-confirmation", language, challenge);

    private string Participant(string path, string language, string credential) =>
        $"{ApplicationOrigin}{path}?lang={Uri.EscapeDataString(language)}#{Uri.EscapeDataString(credential)}";
}
