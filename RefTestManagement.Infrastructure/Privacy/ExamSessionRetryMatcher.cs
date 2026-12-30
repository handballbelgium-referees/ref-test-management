using System.Security.Cryptography;
using System.Text;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Microsoft.AspNetCore.DataProtection;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Privacy;

/// <summary>Bind only a digest to the original roster place and deadline, never a recoverable identity.</summary>
public sealed class ExamSessionRetryMatcher(IDataProtectionProvider provider) : IExamSessionRetryMatcher
{
    private readonly ITimeLimitedDataProtector _protector = provider
        .CreateProtector("RefTestManagement.ExamSessionRetry.v1").ToTimeLimitedDataProtector();

    public string Protect(ExamSessionEntry entry, RefTestParticipant participant)
    {
        var expiry = DateTime.SpecifyKind(entry.SubmittedAtUtc.Add(ExamSessionEntry.RetryWindow), DateTimeKind.Utc);
        return Convert.ToBase64String(_protector.Protect(Digest(entry, participant), new DateTimeOffset(expiry)));
    }

    public bool Matches(ExamSessionEntry entry, RefTestParticipant participant, DateTime now)
    {
        if (!entry.CanRetry(now))
            return false;

        try
        {
            var stored = _protector.Unprotect(Convert.FromBase64String(entry.ProtectedMatch!), out var expiry);
            return expiry.UtcDateTime > now && CryptographicOperations.FixedTimeEquals(stored, Digest(entry, participant));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Corrupt, expired and unavailable keys all produce the same public failure.
            return false;
        }
    }

    private static byte[] Digest(ExamSessionEntry entry, RefTestParticipant participant)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        // BinaryWriter prefixes each UTF-8 string with its byte length, avoiding ambiguous field boundaries.
        writer.Write(participant.FirstName.Trim().Normalize());
        writer.Write(participant.LastName.Trim().Normalize());
        writer.Write(PrivacyWithdrawalChallenge.NormalizeEmail(participant.Email));
        writer.Write(entry.SessionId.ToString("N"));
        writer.Write(entry.Id.ToString("N"));
        var bytes = buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length));
        var digest = SHA256.HashData(bytes);
        CryptographicOperations.ZeroMemory(bytes);
        return digest;
    }
}
