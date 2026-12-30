using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>Commit the first valid start and the permanent roster lock in one versioned save.</summary>
public static class ExamSessionLifecycle
{
    /// <summary>
    /// False means another writer changed the session or attempt. The caller must revalidate
    /// the original credential, consent, status and clock against fresh state before retrying.
    /// </summary>
    public static async Task<bool> TryStartAsync(
        RefTestManagementContext context, RefTest attempt, string noticeVersion, DateTime now,
        bool allowRetry, CancellationToken cancellationToken)
    {
        ExamSession? session = null;
        if (attempt.ExamSessionEntryId is { } entryId)
        {
            session = await context.ExamSessions.SingleOrDefaultAsync(
                s => context.ExamSessionEntries.Any(e => e.Id == entryId && e.SessionId == s.Id
                    && e.Disposition == ExamEntryDisposition.Active && e.Failure == null), cancellationToken)
                ?? throw new InvalidRefTestStatusException("This attempt is no longer available.");
        }

        attempt.Start(noticeVersion, now);
        session?.LockRoster(now);
        try
        {
            await context.SaveChangesWithRetryAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (session != null)
        {
            // A concurrent first start can also violate the audit stream's unique version before
            // the session UPDATE runs. Only retry that failure if a competing write is observable.
            var sessionVersion = context.Entry(session).Property(s => s.Version).OriginalValue;
            var attemptVersion = context.Entry(attempt).Property(t => t.Version).OriginalValue;
            context.Entry(session).State = EntityState.Detached;
            context.Entry(attempt).State = EntityState.Detached;
            // EF can report a concurrency failure without running SaveChangesFailed. Do not
            // flush audit rows from the lost attempt alongside newly generated events.
            var streams = new[] { session.Id.ToString(), attempt.Id.ToString() };
            foreach (var audit in context.AuditEvents.Local.Where(a => streams.Contains(a.StreamId)).ToArray())
            {
                if (context.Entry(audit).State == EntityState.Added)
                    context.Entry(audit).State = EntityState.Detached;
            }

            if (allowRetry && ex is DbUpdateException && !cancellationToken.IsCancellationRequested &&
                (ex is DbUpdateConcurrencyException ||
                await context.ExamSessions.AsNoTracking().AnyAsync(
                    s => s.Id == session.Id && s.Version != sessionVersion, cancellationToken) ||
                !await context.RefTests.AsNoTracking().AnyAsync(
                    t => t.Id == attempt.Id && t.Version == attemptVersion, cancellationToken)))
                return false;

            throw;
        }
    }
}
