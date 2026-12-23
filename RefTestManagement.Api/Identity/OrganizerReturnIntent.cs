using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Handball.Belgium.RefTestManagement.Api.Identity;

/// <summary>Short-lived account continuity evidence for navigation only. Never grants access.</summary>
public sealed class OrganizerReturnIntent(IDataProtectionProvider provider)
{
    private readonly ITimeLimitedDataProtector protector = provider
        .CreateProtector("OrganizerReturnIntent.v1")
        .ToTimeLimitedDataProtector();

    public string Issue(string subject) => protector.Protect(subject, TimeSpan.FromMinutes(10));

    public bool Matches(string? evidence, string subject)
    {
        if (string.IsNullOrWhiteSpace(evidence) || string.IsNullOrWhiteSpace(subject)) return false;
        try
        {
            return string.Equals(protector.Unprotect(evidence), subject, StringComparison.Ordinal);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
