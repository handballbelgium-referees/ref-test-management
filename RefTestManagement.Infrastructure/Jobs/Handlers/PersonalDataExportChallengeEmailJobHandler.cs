using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>Sends a verification email using the request record's protected retry state.</summary>
public sealed class PersonalDataExportChallengeEmailJobHandler(
    RefTestManagementContext context,
    IEmailService emailService,
    IPersonalDataExportKeyProtection keyProtection,
    ILogger<PersonalDataExportChallengeEmailJobHandler> logger) : IJobHandler
{
    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        var payload = JobPayload.Deserialize<PersonalDataExportChallengeEmailPayload>(job, logger);
        var request = await context.PersonalDataExportRequests
            .SingleOrDefaultAsync(candidate => candidate.Id == payload.RequestId, cancellationToken);

        if (request is null || request.VerifiedAt is not null || request.ChallengeEmailSentAt is not null)
            return;

        var now = DateTime.UtcNow;
        if (request.ExpiresAt <= now)
        {
            if (request.ClearExpiredChallenge(now))
                await context.SaveChangesWithRetryAsync(cancellationToken);
            OperationalDiagnostic.Write(logger, DiagnosticCode.DeliveryObsolete, DiagnosticOperation.Verification,
                DiagnosticOutcome.Skipped, LogLevel.Information, job.JobType);
            return;
        }

        var protectedKey = request.ProtectedDeliveryKey;
        if (string.IsNullOrEmpty(protectedKey))
        {
            request.ClearForPrivacyErasure();
            await context.SaveChangesWithRetryAsync(cancellationToken);
            return;
        }

        string key;
        try
        {
            key = keyProtection.Unprotect(protectedKey);
        }
        catch (Exception)
        {
            // A lost or invalid data-protection key cannot be repaired by a job retry. Clear the
            // recipient/challenge data and quarantine the job without persisting exception text.
            request.ClearForPrivacyErasure();
            await context.SaveChangesWithRetryAsync(cancellationToken);
            throw new JobPayloadException(DiagnosticCode.VerificationFailed);
        }

        var recipientEmail = request.Email;
        var expiresAt = request.ExpiresAt;
        var version = request.Version;
        var keyHash = request.KeyHash;
        var checkingMailbox = false;

        async Task<bool> CanDispatchAsync(CancellationToken ct)
        {
            // EmailService masks both database and provider failures. A failed gate must
            // leave the protected key and provider-attempt count intact for retry.
            checkingMailbox = true;
            var allowed = await MailboxReviewService.CanDispatchChallengeAsync(context, recipientEmail,
                token => context.PersonalDataExportRequests.AsNoTracking().AnyAsync(
                    candidate => candidate.Id == payload.RequestId
                                 && candidate.Version == version
                                 && candidate.VerifiedAt == null
                                 && candidate.ExpiresAt > DateTime.UtcNow
                                 && candidate.Email == recipientEmail
                                 && candidate.KeyHash != null && candidate.KeyHash == keyHash
                                 && candidate.ProtectedDeliveryKey == protectedKey
                                 && candidate.ChallengeEmailSentAt == null, token),
                () => request.ClearForPrivacyErasure(), job, ct, withdrawal: false);
            checkingMailbox = false;
            return allowed;
        }

        try
        {
            var wasSent = await emailService.SendPersonalDataExportVerificationAsync(
                recipientEmail,
                key,
                expiresAt,
                CanDispatchAsync,
                cancellationToken);
            if (!wasSent)
                return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            if (!checkingMailbox && request.MarkChallengeEmailDeliveryFailed(DateTime.UtcNow))
                await context.SaveChangesWithRetryAsync(cancellationToken);

            // The worker needs only the retryable failure type. Do not retain provider content.
            throw new PersonalDataExportEmailDeliveryException();
        }

        now = DateTime.UtcNow;
        if (request.MarkChallengeEmailDelivered(now))
            await context.SaveChangesWithRetryAsync(cancellationToken);
        else if (request.ClearExpiredChallenge(now))
            await context.SaveChangesWithRetryAsync(cancellationToken);
    }
}

/// <summary>A retryable challenge-email failure with no recipient or key in its message.</summary>
public sealed class PersonalDataExportEmailDeliveryException()
    : Exception("Personal-data export verification email delivery failed.");
