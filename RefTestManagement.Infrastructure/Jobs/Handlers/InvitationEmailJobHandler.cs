using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>
/// Sends a participant their invitation and records that it went out.
/// </summary>
public sealed class InvitationEmailJobHandler(
    IEmailService emailService,
    RefTestManagementContext context,
    IRefTestSubscriptionService subscriptionService,
    IRefTestInvitationTokenProtection tokenProtection,
    ILogger<InvitationEmailJobHandler> logger,
    RefTestExpirationConfiguration? configuration = null,
    TimeProvider? timeProvider = null,
    FeatureAccess? features = null,
    MailDispatchReceiptStore? receipts = null) : IJobHandler
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _validity = (configuration ?? new RefTestExpirationConfiguration()).ExpirationIfNotStarted;

    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (job.Status is not (JobStatus.Processing or JobStatus.Pending))
            return;

        var payload = JobPayload.Deserialize<InvitationEmailPayload>(job, logger);
        var attempt = await LoadDeliverableAsync(job, payload, cancellationToken);
        if (attempt is null || !await FeatureDispatchPolicy.AllowAsync(
            job, features, _clock.GetUtcNow().UtcDateTime, cancellationToken))
            return;
        if (receipts is null)
            throw new InvalidOperationException("Mail dispatch receipts unavailable.");

        var token = tokenProtection.Unprotect(attempt.ProtectedInvitationToken!);
        if (attempt.Token != RefTest.HashToken(token))
            throw new InvalidOperationException("Protected invitation token does not match the stored token hash.");

        async Task<bool> StillDeliverableAsync(string address, CancellationToken ct)
        {
            var current = await LoadDeliverableAsync(job, payload, ct);
            if (current is null)
                return false;
            if (current.Version != attempt.Version || current.Email != address)
            {
                // The token and schedule still match, but the address or message may have
                // changed during rendering. Prepare it again from scratch on the next pass.
                job.DeferUntil(job.ExecuteAfter);
                return false;
            }

            return await FeatureDispatchPolicy.AllowAsync(job, features, _clock.GetUtcNow().UtcDateTime, ct);
        }

        async Task<bool> CheckReservationAsync(RefTestManagementContext writer, CancellationToken ct)
        {
            // The authorization/feature lookup above is outside the short database transaction.
            // Recheck the rendered snapshot and its delivery window under the reservation lock.
            var current = await LoadDeliverableAsync(job, payload, ct, writer);
            return current != null && current.Version == attempt.Version && current.Email == attempt.Email;
        }

        ServiceLoggerMessages.LogSendingInvitationEmail(logger, payload.RefTestId);

        var wasAccepted = await receipts.DispatchAsync(job, [attempt.Email],
            (address, finalCheck, ct) => emailService.SendRefTestInvitationAsync(
                payload.RefTestId, attempt.FullName, address, token,
                attempt.NumberOfQuestions, attempt.MaxTimeInMinutes, RefTestWindow.From(attempt, _validity),
                finalCheck, ct),
            StillDeliverableAsync,
            cancellationToken, CheckReservationAsync);
        if (!wasAccepted)
            return;

        // A send may have been in flight when staff rotated the link or consent was withdrawn.
        // Never clear a replacement credential or overwrite the new participant state.
        var refTest = await context.RefTests.FindAsync([attempt.Id], cancellationToken);
        if (refTest is null)
            return;
        await context.Entry(refTest).ReloadAsync(cancellationToken);
        if (context.Entry(refTest).State == EntityState.Detached || refTest.IsAnonymized
            || refTest.Token != attempt.Token || refTest.InvitationSentAt.HasValue)
            return;

        refTest.SendInvitation(_clock.GetUtcNow().UtcDateTime);
        await context.SaveChangesWithRetryAsync(cancellationToken);

        await subscriptionService.PublishInvitationSentAsync(
            refTest.Id,
            refTest.InvitationSentAt!.Value,
            cancellationToken);
    }

    private async Task<RefTest?> LoadDeliverableAsync(
        Job job, InvitationEmailPayload payload, CancellationToken cancellationToken,
        RefTestManagementContext? writer = null)
    {
        // Read both sides together. A claimed job can be cancelled or reclaimed while the
        // email is rendered, and a tracked attempt can predate a concurrent reschedule.
        var db = writer ?? context;
        var current = await db.RefTests.AsNoTracking().SingleOrDefaultAsync(
            r => r.Id == payload.RefTestId && db.Jobs.Any(j =>
                j.Id == job.Id && j.Version == job.Version && j.Status == job.Status
                && (j.RefTestId == null || j.RefTestId == r.Id)), cancellationToken);
        var now = _clock.GetUtcNow().UtcDateTime;
        if (current is null || current.IsAnonymized || current.Status != RefTestStatus.Pending
            || current.InvitationSentAt.HasValue || current.IsExpired(_validity, now)
            || string.IsNullOrEmpty(payload.TokenHash) || current.Token != payload.TokenHash
            || string.IsNullOrEmpty(current.ProtectedInvitationToken)
            || current.ScheduleRevision != payload.ScheduleRevision
            || (payload.Intent is null && current.ScheduleRevision.HasValue)
            || (payload.Intent is { } intent && !Enum.IsDefined(intent))
            || (payload.Intent != InvitationIntent.Manual && !current.SendInvitationsAutomatically))
        {
            ServiceLoggerMessages.LogSkippingStaleInvitationEmail(logger, payload.RefTestId);
            if (current is not null && !current.InvitationSentAt.HasValue)
                job.RetireDelivery(JobDisposition.Obsolete, now);
            return null;
        }

        var planned = RefTestWindow.PlannedInvitationAt(current);
        var dispatch = planned > job.ExecuteAfter ? planned.Value : job.ExecuteAfter;
        if (dispatch > now || job.LockedUntil <= now)
        {
            job.DeferUntil(dispatch > now ? dispatch : now);
            return null;
        }

        return current;
    }
}
