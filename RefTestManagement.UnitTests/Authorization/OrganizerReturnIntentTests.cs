using Handball.Belgium.RefTestManagement.Api.Identity;
using Microsoft.AspNetCore.DataProtection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class OrganizerReturnIntentTests
{
    [Fact]
    public void OnlyCurrentAccountCanContinueAndExpiredEvidenceIsIgnored()
    {
        var provider = new EphemeralDataProtectionProvider();
        var service = new OrganizerReturnIntent(provider);
        var evidence = service.Issue("one");
        var ticket = service.Read(evidence, "one", "");
        Assert.NotNull(ticket);
        Assert.NotEqual(ticket, service.Read(service.Issue("one"), "one", ""));
        Assert.Null(service.Read(evidence, "one", "other issuer"));
        Assert.Null(service.Read(evidence, "two", ""));
        Assert.Null(service.Read(evidence, "ONE", ""));
        Assert.Null(service.Read(null, "one", ""));
        Assert.Null(service.Read("unavailable", "one", ""));
        var expired = provider.CreateProtector("OrganizerReturnIntent.v1")
            .ToTimeLimitedDataProtector().Protect("one", DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Null(service.Read(expired, "one", ""));
    }
}
