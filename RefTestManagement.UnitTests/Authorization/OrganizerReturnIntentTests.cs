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
        Assert.True(service.Matches(evidence, "one"));
        Assert.False(service.Matches(evidence, "two"));
        Assert.False(service.Matches(evidence, "ONE"));
        Assert.False(service.Matches(null, "one"));
        Assert.False(service.Matches("unavailable", "one"));
        var expired = provider.CreateProtector("OrganizerReturnIntent.v1")
            .ToTimeLimitedDataProtector().Protect("one", DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.False(service.Matches(expired, "one"));
    }
}
