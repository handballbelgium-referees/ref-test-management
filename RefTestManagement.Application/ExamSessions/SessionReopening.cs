using System.Security.Cryptography;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.ExamSessions;

/// <summary>Bulk operations identify affected rows but never issue a confirmation for the whole batch.</summary>
public sealed class SessionReopeningRequiredException(bool answerKeyExposed, string? fingerprint = null)
    : Exception(fingerprint is null
        ? "Review this RefTest individually to reopen the sitting."
        : "Acknowledge reopening the sitting. Previously published results will remain available.")
{
    public bool AnswerKeyExposed { get; } = answerKeyExposed;
    public string? Fingerprint { get; } = fingerprint;
    public string ErrorCode => Fingerprint is null ? "REFTEST_REOPEN_SINGLE" : "REFTEST_REOPEN_REQUIRED";
}

/// <summary>The same versioned disclosure warning binds schedule, reset and revival confirmations.</summary>
internal sealed record SessionReopening(Guid SessionId, long Version, long Revision, long Cycle,
    bool Closed, bool AnswerKeyExposed)
{
    internal static SessionReopening? Snapshot(ExamSession? session) => session is null ? null :
        new(session.Id, session.Version, session.PublicationRevision, session.PublicationCycle,
            session.PublicationClosedAtUtc.HasValue, session.AnswerKeyExposed);

    internal static async Task<ExamSession?> CheckScopeAsync(IRefTestUnitOfWork work, RefTest attempt, int count,
        string? fingerprint, bool acknowledged, CancellationToken ct)
    {
        var session = attempt.ExamSessionEntryId.HasValue
            ? await work.GetPublicationSessionAsync(attempt, ct) ?? throw new RefTestScheduleConflictException()
            : null;
        if (session?.PublicationClosedAtUtc is null)
        {
            if (acknowledged || fingerprint != null)
                throw new RefTestScheduleConflictException();
        }
        else if (count != 1)
            throw new SessionReopeningRequiredException(session.AnswerKeyExposed);
        return session;
    }

    internal static async Task ConfirmRetakeAsync(IRefTestUnitOfWork work, ExamSession? session, RefTest attempt,
        RefTestResetType? resetType, bool regenerateToken, RefTestScheduleRequest? replacement,
        string? fingerprint, bool acknowledged, DateTime nowUtc, CancellationToken ct)
    {
        if (session?.PublicationClosedAtUtc is null)
        {
            session?.TouchPublication(nowUtc);
            return;
        }

        // Bind the requested opening and interval, not a ticking preview when opening immediately.
        var proposal = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Session = Snapshot(session), attempt.Id, attempt.Version, resetType, regenerateToken, replacement
        });
        var expected = Convert.ToHexString(SHA256.HashData(proposal));
        if (fingerprint != null && fingerprint != expected)
            throw new RefTestScheduleConflictException();
        if (!acknowledged || fingerprint is null)
            throw new SessionReopeningRequiredException(session.AnswerKeyExposed, expected);

        var prior = await work.GetClosedCycleAsync(session, ct);
        session.ReopenPublication(prior, nowUtc);
    }
}
