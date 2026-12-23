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
        var proofs = service.Issue("one");
        var evidence = proofs.Reference;
        var ticket = service.Read(evidence, "one", "");
        Assert.NotNull(ticket);
        Assert.Equal(ticket, service.ReadCancellation(proofs.Cancellation));
        Assert.Null(service.ReadCancellation(proofs.Reference));
        Assert.Null(service.Read(proofs.Cancellation, "one", ""));
        Assert.Null(service.ReadCancellation(new string('x', 4097)));
        Assert.NotEqual(ticket, service.Read(service.Issue("one").Reference, "one", ""));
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
