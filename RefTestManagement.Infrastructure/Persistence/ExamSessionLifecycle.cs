using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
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
        Guid? noticeReceiptId, TimeSpan validity, TimeProvider clock, CancellationToken cancellationToken) =>
        context.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            for (var pass = 0; ; pass++)
            {
                // Use the credential only to locate the immutable membership. Read the guard
                // before testing eligibility and validate the credential again after any wait.
                IQueryable<RefTest> candidate;
                if (RefTest.IsValidTokenFormat(token))
                    candidate = context.RefTests.WithParticipantToken(token);
                else if (credentials.TryUnprotect(token, out var claims) && claims is not null)
                    candidate = context.RefTests.Where(t => t.Id == claims.RefTestId && t.Token == claims.InvitationTokenHash);
                else
                    throw new RefTestNotFoundException();

                var session = await LoadGuardAsync(context, candidate, ct);
                var attempt = await context.RefTests.FindByParticipantCredentialAsync(token, credentials, ct)
                    ?? throw new RefTestNotFoundException();
                attempt.EnsureParticipantAccess();
                if (attempt.ExamSessionEntryId is { } entryId && (session is null ||
                    !await context.ExamSessionEntries.AnyAsync(e => e.Id == entryId && e.SessionId == session.Id &&
                        e.Disposition == ExamEntryDisposition.Active && e.Failure == null, ct)))
                    throw new RefTestNotFoundException();
                if (session?.PublicationClosedAtUtc is not null)
                    throw new RefTestExpiredException();
                if (attempt.Status == RefTestStatus.InProgress)
                {
                    var now = clock.GetUtcNow().UtcDateTime;
                    if (!attempt.CanResumeAt(now))
                        throw new RefTestExpiredException();
                    return (attempt, now, false);
                }

                if (attempt.Status == RefTestStatus.Expired)
                    throw new RefTestExpiredException();

                var savedAt = await TryStartAsync(context, session, attempt, token, credentials, noticeReceiptId,
                    validity, clock, pass == 0, ct);
                if (savedAt.HasValue)
                    return (attempt, savedAt.Value, true);
            }
        }, cancellationToken);

    /// <summary>Acquire the tracked session revision before reading the attempt's mutable state.</summary>
    internal static async Task<ExamSession?> LoadGuardAsync(RefTestManagementContext context,
        IQueryable<RefTest> candidate, CancellationToken cancellationToken)
    {
        var guard = from attempt in candidate
                    join entry in context.ExamSessionEntries on attempt.ExamSessionEntryId equals entry.Id
                    join session in context.ExamSessions on entry.SessionId equals session.Id
                    select session;
        var current = await guard.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (current is null)
            return null;

        // A bulk operation can revisit the same sitting after a separately committed write.
        var tracked = context.ExamSessions.Local.FirstOrDefault(s => s.Id == current.Id);
        if (tracked is not null)
        {
            if (context.Entry(tracked).State != EntityState.Unchanged)
                throw new InvalidOperationException("The session already has pending changes.");
            context.Entry(tracked).State = EntityState.Detached;
        }
        context.Attach(current);
        return current;
    }

    // A lock wait crossed the last-start deadline. Re-read the attempt and process expiry
    // without committing the attempted start, its audit stream or its roster lock.
    private sealed class DeadlinePassedException : Exception;

    // Null means another writer changed the session or attempt. Retry with a fresh read.
    private static async Task<DateTime?> TryStartAsync(
        RefTestManagementContext context, ExamSession? session, RefTest attempt, string token, IRefTestSessionTokenService credentials,
        Guid? noticeReceiptId, TimeSpan validity, TimeProvider clock, bool allowRetry, CancellationToken cancellationToken)
    {
        // Reading the roster may have blocked. Check the browser credential and the window
        // after that wait. The versioned save also guards the invitation digest and consent.
        var now = clock.GetUtcNow().UtcDateTime;
        if (!RefTest.IsValidTokenFormat(token) &&
            (!credentials.TryUnprotect(token, out var claims) || claims is null || !credentials.IsValidFor(claims, attempt)))
            throw new RefTestNotFoundException();

        var priorEvents = context.AuditEvents.Local.ToHashSet();
        try
        {
            RefTestNoticeEvidence? proof = null;
            if (!attempt.IsExpired(validity, now))
            {
                if (attempt.Status != RefTestStatus.Pending)
                    throw new InvalidRefTestStatusException("RefTest can only be started from Pending status");
                var opening = attempt.ScheduledAt ?? attempt.CreatedAt;
                if (opening > now)
                    throw new RefTestValidationException(
                        $"This ref test is not yet available. It can be started from {opening:yyyy-MM-dd HH:mm} UTC");
                if (!noticeReceiptId.HasValue || !attempt.PrivacyNoticeAcceptedAt.HasValue)
                    throw new RefTestValidationException("The current privacy notice must be accepted before starting");

                proof = await PrivacyNoticeEvidenceStore.RequirePendingAsync(context, attempt, clock, cancellationToken);
                if (proof.Id != noticeReceiptId)
                    throw new PrivacyNoticeChangedException();
            }

            // Re-evaluate the independent exam clock after waiting for the proof.
            now = clock.GetUtcNow().UtcDateTime;
            if (attempt.IsExpired(validity, now))
            {
                attempt.Expire(now);
                proof = null;
            }
            else
            {
                if (proof == null || now < proof.AcceptedAtUtc)
                    throw new PrivacyNoticeChangedException();
                // Both the evidence ticks and the provider's timer column must round-trip identically.
                if (context.Database.ProviderName is "Npgsql.EntityFrameworkCore.PostgreSQL" or "MySql.EntityFrameworkCore")
                    now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
                attempt.Start(attempt.PrivacyNoticeVersion!, now, validity);
                proof.BindStart(now);
                session?.LockRoster(now);
            }
            await PrivacyNoticeEvidenceStore.DiscardUnusedAsync(context, attempt.Id, proof?.Id, cancellationToken);
            session?.TouchPublication(now);

            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            if (proof != null)
                await PrivacyNoticeEvidenceStore.CheckWinnerAsync(context, proof.EditionId, clock, ValidatePending, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return now;

            void ValidatePending()
            {
                var winner = clock.GetUtcNow();
                // Do not let the newly staged timer extend an expired pending credential.
                if (!RefTest.IsValidTokenFormat(token) &&
                    (!credentials.TryUnprotect(token, out var live) || live == null || live.ExpiresAt <= winner ||
                        !credentials.IsValidFor(live, attempt)))
                    throw new RefTestNotFoundException();
                if (RefTestExpirationRules.IsPendingDue(attempt.CreatedAt, validity, winner.UtcDateTime,
                    attempt.ScheduledAt, attempt.StartBeforeUtc))
                    throw new DeadlinePassedException();
            }
        }
        catch (Exception ex)
        {
            // A concurrent first start can also violate the audit stream's unique version before
            // the session UPDATE runs. Only retry that failure if a competing write is observable.
            var sessionVersion = session == null ? null : (long?)context.Entry(session).Property(s => s.Version).OriginalValue;
            var revision = session == null ? null : (long?)context.Entry(session).Property(s => s.PublicationRevision).OriginalValue;
            var attemptVersion = context.Entry(attempt).Property(t => t.Version).OriginalValue;
            if (session != null)
                context.Entry(session).State = EntityState.Detached;
            context.Entry(attempt).State = EntityState.Detached;
            foreach (var proof in context.ChangeTracker.Entries<RefTestNoticeEvidence>()
                .Where(e => e.Entity.RefTestId == attempt.Id).ToArray())
                proof.State = EntityState.Detached;
            // EF can report a concurrency failure without running SaveChangesFailed. Do not
            // flush audit rows from the lost attempt alongside newly generated events.
            var streams = new[] { session?.Id.ToString(), attempt.Id.ToString() };
            foreach (var audit in context.AuditEvents.Local.Where(a => streams.Contains(a.StreamId)).ToArray())
            {
                if (!priorEvents.Contains(audit))
                    context.Entry(audit).State = EntityState.Detached;
            }

            if (ex is DeadlinePassedException)
                return null;

            if (allowRetry && ex is DbUpdateException && !cancellationToken.IsCancellationRequested &&
                (ex is DbUpdateConcurrencyException ||
                session != null && await context.ExamSessions.AsNoTracking().AnyAsync(
                    s => s.Id == session.Id && (s.Version != sessionVersion || s.PublicationRevision != revision), cancellationToken) ||
                !await context.RefTests.AsNoTracking().AnyAsync(
                    t => t.Id == attempt.Id && t.Version == attemptVersion, cancellationToken)))
                return null;

            throw;
        }
    }
}
