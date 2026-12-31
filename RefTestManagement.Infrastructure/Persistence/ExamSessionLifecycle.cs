using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>Commit the first valid start and the permanent roster lock in one versioned save.</summary>
public static class ExamSessionLifecycle
{
    /// <summary>
    /// Repeat the entire decision on a transient database retry. Retrying just the save could
    /// commit a start after the credential or the start window had expired.
    /// </summary>
    public static Task<(RefTest Attempt, DateTime Now, bool Changed)> StartAsync(
        RefTestManagementContext context, string token, IRefTestSessionTokenService credentials,
        string noticeVersion, TimeSpan validity, TimeProvider clock, CancellationToken cancellationToken) =>
        context.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            for (var pass = 0; ; pass++)
            {
                var attempt = await context.RefTests.FindByParticipantCredentialAsync(token, credentials, ct)
                    ?? throw new RefTestNotFoundException();
                attempt.EnsureParticipantAccess();
                if (attempt.Status == RefTestStatus.InProgress)
                {
                    var now = clock.GetUtcNow().UtcDateTime;
                    if (!attempt.CanResumeAt(now))
                        throw new RefTestExpiredException();
                    return (attempt, now, false);
                }

                if (attempt.Status == RefTestStatus.Expired)
                    throw new RefTestExpiredException();

                var savedAt = await TryStartAsync(context, attempt, token, credentials, noticeVersion,
                    validity, clock, pass == 0, ct);
                if (savedAt.HasValue)
                    return (attempt, savedAt.Value, true);
            }
        }, cancellationToken);

    // Null means another writer changed the session or attempt. Retry with a fresh read.
    private static async Task<DateTime?> TryStartAsync(
        RefTestManagementContext context, RefTest attempt, string token, IRefTestSessionTokenService credentials,
        string noticeVersion, TimeSpan validity, TimeProvider clock, bool allowRetry, CancellationToken cancellationToken)
    {
        ExamSession? session = null;
        if (attempt.ExamSessionEntryId is { } entryId)
        {
            session = await context.ExamSessions.SingleOrDefaultAsync(
                s => context.ExamSessionEntries.Any(e => e.Id == entryId && e.SessionId == s.Id
                    && e.Disposition == ExamEntryDisposition.Active && e.Failure == null), cancellationToken)
                ?? throw new RefTestNotFoundException();
        }

        // Reading the roster may have blocked. Check the browser credential and the window
        // after that wait. The versioned save also guards the invitation digest and consent.
        var now = clock.GetUtcNow().UtcDateTime;
        if (!RefTest.IsValidTokenFormat(token) &&
            (!credentials.TryUnprotect(token, out var claims) || claims is null || !credentials.IsValidFor(claims, attempt)))
            throw new RefTestNotFoundException();

        if (attempt.IsExpired(validity, now))
            attempt.Expire(now);
        else
        {
            attempt.Start(noticeVersion, now, validity);
            session?.LockRoster(now);
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return now;
        }
        catch (Exception ex)
        {
            // A concurrent first start can also violate the audit stream's unique version before
            // the session UPDATE runs. Only retry that failure if a competing write is observable.
            var sessionVersion = session == null ? null : (long?)context.Entry(session).Property(s => s.Version).OriginalValue;
            var attemptVersion = context.Entry(attempt).Property(t => t.Version).OriginalValue;
            if (session != null)
                context.Entry(session).State = EntityState.Detached;
            context.Entry(attempt).State = EntityState.Detached;
            // EF can report a concurrency failure without running SaveChangesFailed. Do not
            // flush audit rows from the lost attempt alongside newly generated events.
            var streams = new[] { session?.Id.ToString(), attempt.Id.ToString() };
            foreach (var audit in context.AuditEvents.Local.Where(a => streams.Contains(a.StreamId)).ToArray())
            {
                if (context.Entry(audit).State == EntityState.Added)
                    context.Entry(audit).State = EntityState.Detached;
            }

            if (allowRetry && ex is DbUpdateException && !cancellationToken.IsCancellationRequested &&
                (ex is DbUpdateConcurrencyException ||
                session != null && await context.ExamSessions.AsNoTracking().AnyAsync(
                    s => s.Id == session.Id && s.Version != sessionVersion, cancellationToken) ||
                !await context.RefTests.AsNoTracking().AnyAsync(
                    t => t.Id == attempt.Id && t.Version == attemptVersion, cancellationToken)))
                return null;

            throw;
        }
    }
}
