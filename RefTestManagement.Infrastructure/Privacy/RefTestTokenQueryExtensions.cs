using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Privacy;

public static class RefTestTokenQueryExtensions
{
    /// <summary>
    /// Both forms of participant access share one lease per invitation. Keep invitation digests
    /// out of observable keys and keep the lease stable through unrelated edits and timer changes.
    /// </summary>
    public static string ParticipantLeaseKey(this RefTest attempt) =>
        TokenService.Hash($"RefTestManagement.ParticipantLease.v1:{attempt.Id:N}:{attempt.Token}");

    /// <summary>Always read the committed binding for a long-lived participant stream.</summary>
    public static Task<RefTest?> ReadParticipantAccessAsync(
        this IQueryable<RefTest> query, string credential, IRefTestSessionTokenService sessions,
        CancellationToken cancellationToken) =>
        query.AsNoTracking().Where(attempt => !attempt.IsAnonymized)
            .FindByParticipantCredentialAsync(credential, sessions, cancellationToken);

    public static IQueryable<RefTest> WithParticipantToken(this IQueryable<RefTest> query, string token)
    {
        var tokenHash = RefTest.HashToken(token);
        return query.Where(refTest => refTest.Token == tokenHash);
    }

    public static async Task<RefTest?> FindByParticipantCredentialAsync(
        this IQueryable<RefTest> query,
        string credential,
        IRefTestSessionTokenService sessionTokenService,
        CancellationToken cancellationToken)
    {
        if (RefTest.IsValidTokenFormat(credential))
        {
            return await query
                .WithParticipantToken(credential)
                .FirstOrDefaultAsync(cancellationToken);
        }

        if (!sessionTokenService.TryUnprotect(credential, out var claims) || claims is null)
            return null;

        var refTest = await query.FirstOrDefaultAsync(
            candidate =>
                candidate.Id == claims.RefTestId
                && candidate.Token == claims.InvitationTokenHash,
            cancellationToken);
        return refTest is not null && sessionTokenService.IsValidFor(claims, refTest)
            ? refTest
            : null;
    }
}
