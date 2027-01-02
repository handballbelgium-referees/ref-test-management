using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>Sends a withdrawal verification email using the challenge's protected retry state.</summary>
public sealed class PrivacyWithdrawalChallengeEmailJobHandler(
    RefTestManagementContext context,
    IEmailService emailService,
    IPersonalDataExportKeyProtection keyProtection,
    BackgroundJobConfiguration jobConfiguration,
    ILogger<PrivacyWithdrawalChallengeEmailJobHandler> logger) : IJobHandler
{
    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        var payload = JobPayload.Deserialize<PrivacyWithdrawalChallengeEmailPayload>(job, logger);
        var challenge = await context.PrivacyWithdrawalChallenges
            .SingleOrDefaultAsync(candidate => candidate.Id == payload.ChallengeId, cancellationToken);

        if (challenge is null || challenge.VerifiedAt is not null || challenge.ChallengeEmailSentAt is not null)
            return;

        var now = DateTime.UtcNow;
        if (challenge.ExpiresAt <= now)
        {
            if (challenge.ClearExpiredChallenge(now))
                await context.SaveChangesWithRetryAsync(cancellationToken);
            OperationalDiagnostic.Write(logger, DiagnosticCode.DeliveryObsolete, DiagnosticOperation.Verification,
                DiagnosticOutcome.Skipped, LogLevel.Information, job.JobType);
            return;
        }

        var protectedKey = challenge.ProtectedDeliveryKey;
        if (string.IsNullOrEmpty(protectedKey))
        {
            challenge.ClearForPrivacyErasure();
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
            // A lost protection key cannot be repaired by retrying. Clear challenge PII and
            // quarantine the job without persisting the protected value or exception text.
            challenge.ClearForPrivacyErasure();
            await context.SaveChangesWithRetryAsync(cancellationToken);
            throw new JobPayloadException(DiagnosticCode.VerificationFailed);
        }

        var recipientEmail = challenge.Email;
        var expiresAt = challenge.ExpiresAt;
        var version = challenge.Version;
        var keyHash = challenge.KeyHash;
        var checkingMailbox = false;

        async Task<bool> CanDispatchAsync(CancellationToken ct)
        {
            // EmailService masks both database and provider failures. A failed gate must
            // leave the protected key and provider-attempt count intact for retry.
            checkingMailbox = true;
            var allowed = await MailboxReviewService.CanDispatchChallengeAsync(context, recipientEmail,
                token => context.PrivacyWithdrawalChallenges.AsNoTracking().AnyAsync(
                    candidate => candidate.Id == payload.ChallengeId
                                 && candidate.Version == version
                                 && candidate.VerifiedAt == null
                                 && candidate.ExpiresAt > DateTime.UtcNow
                                 && candidate.Email == recipientEmail
                                 && candidate.KeyHash != null && candidate.KeyHash == keyHash
                                 && candidate.ProtectedDeliveryKey == protectedKey
                                 && candidate.ChallengeEmailSentAt == null, token),
                () => challenge.ClearForPrivacyErasure(), job, ct, withdrawal: true);
            checkingMailbox = false;
            return allowed;
        }

        try
        {
            var wasSent = await emailService.SendPrivacyWithdrawalVerificationAsync(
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
            // ProcessJobAsync applies MarkAsFailed after this handler throws, so this run is
            // job.Attempts + 1. Keep the current key for retries, but expire it on the final run.
            var isFinalAttempt = job.Attempts + 1 >= jobConfiguration.MaxAttempts;
            if (!checkingMailbox && challenge.MarkChallengeEmailDeliveryFailed(DateTime.UtcNow, isFinalAttempt))
                await context.SaveChangesWithRetryAsync(cancellationToken);

            // Provider failures can echo the recipient or one-time key. Only the retryable
            // failure type crosses this boundary.
            throw new PrivacyWithdrawalEmailDeliveryException();
        }

        now = DateTime.UtcNow;
        if (challenge.MarkChallengeEmailDelivered(now))
            await context.SaveChangesWithRetryAsync(cancellationToken);
        else if (challenge.ClearExpiredChallenge(now))
            await context.SaveChangesWithRetryAsync(cancellationToken);
    }
}

/// <summary>A retryable withdrawal-email failure without recipient or challenge-key details.</summary>
public sealed class PrivacyWithdrawalEmailDeliveryException()
    : Exception("Privacy-withdrawal verification email delivery failed.");
