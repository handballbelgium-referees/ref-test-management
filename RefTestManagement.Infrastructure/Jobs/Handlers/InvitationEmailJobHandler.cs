using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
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
    RefTestExpirationConfiguration? expiration = null,
    TimeProvider? timeProvider = null) : IJobHandler
{
    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        // A worker scope can outlive a claim. Never trust a previous tracked snapshot.
        var claimedVersion = job.Version;
        await context.Entry(job).ReloadAsync(cancellationToken);
        if (context.Entry(job).State == EntityState.Detached || job.Version != claimedVersion
            || job.Status is not (JobStatus.Pending or JobStatus.Processing))
        {
            // The worker loop marks returned jobs complete. It must not save a newer claim.
            context.Entry(job).State = EntityState.Detached;
            return;
        }

        var payload = JobPayload.Deserialize<InvitationEmailPayload>(job, logger);

        var refTest = await context.RefTests
            .FirstOrDefaultAsync(r => r.Id == payload.RefTestId, cancellationToken);

        if (refTest is not null)
            await context.Entry(refTest).ReloadAsync(cancellationToken);
        if (refTest != null && !refTest.SendInvitationsAutomatically && payload.Origin == DeliveryOrigin.Legacy)
        {
            job.MarkAsPermanentlyFailed("Legacy delivery needs review");
            return;
        }
        if (refTest is null || context.Entry(refTest).State == EntityState.Detached
            || (!refTest.SendInvitationsAutomatically && payload.Origin != DeliveryOrigin.Manual)
            || refTest.Status != RefTestStatus.Pending || refTest.IsAnonymized || refTest.InvitationSentAt.HasValue
            || refTest.IsExpired((expiration ?? new RefTestExpirationConfiguration()).ExpirationIfNotStarted,
                timeProvider?.GetUtcNow().UtcDateTime)
            || string.IsNullOrWhiteSpace(payload.Email)
            || PrivacyWithdrawalChallenge.NormalizeEmail(refTest.Email) != PrivacyWithdrawalChallenge.NormalizeEmail(payload.Email)
            || string.IsNullOrEmpty(payload.TokenHash)
            || refTest.Token != payload.TokenHash
            || string.IsNullOrEmpty(refTest.ProtectedInvitationToken))
        {
            job.Cancel("Invitation no longer eligible");
            ServiceLoggerMessages.LogSkippingStaleInvitationEmail(logger, payload.RefTestId);
            return;
        }

        RefTest.ValidateQuestions(refTest.NumberOfQuestions, refTest.QuestionIds);
        var token = tokenProtection.Unprotect(refTest.ProtectedInvitationToken);
        if (refTest.Token != RefTest.HashToken(token))
            throw new InvalidOperationException("Protected invitation token does not match the stored token hash.");

        // The optimistic write competes with the edit. Never hold a transaction over I/O.
        // Leave the reservation in place on an ambiguous provider exception.
        refTest.ReserveMailDispatch(job.Id);
        await context.SaveChangesWithRetryAsync(cancellationToken);
        ServiceLoggerMessages.LogSendingInvitationEmail(logger, payload.RefTestId);

        var wasAccepted = await emailService.SendRefTestInvitationAsync(
            payload.RefTestId,
            refTest.FullName,
            refTest.Email,
            token,
            refTest.NumberOfQuestions,
            refTest.MaxTimeInMinutes,
            cancellationToken);
        refTest.ReleaseMailDispatch(job.Id);
        if (!wasAccepted)
        {
            await context.SaveChangesWithRetryAsync(cancellationToken);
            throw new EmailException(refTest.Email);
        }

        refTest.SendInvitation();
        await EfJobQueueStore.CommitAcceptanceAsync(context, job, refTest.InvitationSentAt!.Value, cancellationToken);

        await subscriptionService.PublishInvitationSentAsync(
            refTest.Id,
            refTest.InvitationSentAt!.Value,
            cancellationToken);
    }
}
