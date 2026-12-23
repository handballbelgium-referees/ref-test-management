using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Handball.Belgium.RefTestManagement.Api.Identity;

/// <summary>Short-lived account continuity evidence for navigation only. Never grants access.</summary>
public sealed class OrganizerReturnIntent(IDataProtectionProvider provider, TimeProvider? clock = null)
{
    private readonly ITimeLimitedDataProtector protector = provider
        .CreateProtector("OrganizerReturnIntent.v2")
        .ToTimeLimitedDataProtector();

    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private sealed record Ticket(Guid Attempt, string Subject, string Issuer);

    public string Issue(string subject, string issuer = "") =>
        protector.Protect(JsonSerializer.Serialize(new Ticket(Guid.NewGuid(), subject, issuer)),
            time.GetUtcNow().AddMinutes(10));

    internal (Guid Attempt, DateTimeOffset Expires)? Read(string? evidence, string subject, string issuer)
    {
        if (string.IsNullOrWhiteSpace(evidence) || string.IsNullOrWhiteSpace(subject)) return null;
        try
        {
            var ticket = JsonSerializer.Deserialize<Ticket>(protector.Unprotect(evidence, out var expires));
            if (ticket is null || ticket.Subject != subject || ticket.Issuer != issuer ||
                ticket.Attempt == Guid.Empty || expires <= time.GetUtcNow()) return null;
            return (ticket.Attempt, expires);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}
