using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Handball.Belgium.RefTestManagement.Api.Identity;

/// <summary>Issues a navigation reference and its separate cancellation proof.</summary>
public sealed class OrganizerReturnIntent(IDataProtectionProvider provider, TimeProvider? clock = null)
{
    internal const int MaximumProofLength = 4096;
    private readonly ITimeLimitedDataProtector completion = provider
        .CreateProtector("OrganizerReturnIntent.v3")
        .ToTimeLimitedDataProtector();
    private readonly ITimeLimitedDataProtector cancellation = provider
        .CreateProtector("OrganizerReturnCancellation.v3")
        .ToTimeLimitedDataProtector();

    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private sealed record Ticket(Guid Attempt, string Subject, string Issuer);
    public sealed record Proofs(string Reference, string Cancellation);

    public Proofs Issue(string subject, string issuer = "")
    {
        var attempt = Guid.NewGuid();
        var expires = time.GetUtcNow().AddMinutes(10);
        return new(
            completion.Protect(JsonSerializer.Serialize(new Ticket(attempt, subject, issuer)), expires),
            cancellation.Protect(JsonSerializer.Serialize(attempt), expires));
    }

    internal (Guid Attempt, DateTimeOffset Expires)? Read(string? evidence, string subject, string issuer)
    {
        if (string.IsNullOrWhiteSpace(subject) ||
            ReadProof<Ticket>(completion, evidence) is not { } proof ||
            proof.Value is not { } ticket || ticket.Attempt == Guid.Empty ||
            ticket.Subject != subject || ticket.Issuer != issuer) return null;
        return (ticket.Attempt, proof.Expires);
    }

    internal (Guid Attempt, DateTimeOffset Expires)? ReadCancellation(string? evidence) =>
        ReadProof<Guid>(cancellation, evidence) is { } proof && proof.Value != Guid.Empty
            ? (proof.Value, proof.Expires) : null;

    private (T? Value, DateTimeOffset Expires)? ReadProof<T>(ITimeLimitedDataProtector protector, string? evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence) || evidence.Length > MaximumProofLength) return null;
        try
        {
            var json = protector.Unprotect(evidence, out var expires);
            return expires > time.GetUtcNow() ? (JsonSerializer.Deserialize<T>(json), expires) : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}
