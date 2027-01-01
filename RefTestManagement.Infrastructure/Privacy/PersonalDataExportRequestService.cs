using System.ComponentModel.DataAnnotations;
using System.Data;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Privacy;

/// <summary>Creates and atomically consumes public personal-data export verification challenges.</summary>
public sealed class PersonalDataExportRequestService(
    RefTestManagementContext context,
    IJobEnqueueService jobEnqueueService,
    IPersonalDataExportKeyProtection keyProtection,
    PrivacyChallengeConfiguration configuration,
    ILogger<PersonalDataExportRequestService> logger) : IPersonalDataExportRequestService
{
    public async Task RequestAsync(string? email, CancellationToken cancellationToken)
    {
        var candidateEmail = email?.Trim();
        if (string.IsNullOrEmpty(candidateEmail)
            || candidateEmail.Length > 256
            || !new EmailAddressAttribute().IsValid(candidateEmail))
            return;

        try
        {
            // Use one ID across transient retries. A lost commit acknowledgement must never
            // issue a second challenge or recreate data that was erased after the first commit.
            Guid? attemptedId = null;
            await context.Database.CreateExecutionStrategy().ExecuteAsync(cancellationToken, async ct =>
            {
                context.ChangeTracker.Clear();
                await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                if (attemptedId is Guid id && await context.PersonalDataExportRequests.AnyAsync(r => r.Id == id, ct))
                    return;

                var now = DateTime.UtcNow;
                var decision = await MailboxReviewService.StageAsync(context, candidateEmail, now, ct);
                if (decision.RequiresReview)
                {
                    if (context.ChangeTracker.HasChanges()) await context.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return;
                }
                var storedEmail = await EligibleAddressAsync(candidateEmail, ct);
                if (storedEmail is null) return;
                var key = TokenService.GenerateBase64Url(32);
                var request = PersonalDataExportRequest.Create(
                    storedEmail,
                    key,
                    keyProtection.Protect(key),
                    now,
                    now.AddHours(configuration.PrivacyChallengeKeyLifetimeHours));

                attemptedId = request.Id;
                context.PersonalDataExportRequests.Add(request);
                await jobEnqueueService.EnqueuePersonalDataExportChallengeEmailAsync(
                    new PersonalDataExportChallengeEmailPayload(request.Id),
                    saveChanges: false,
                    unitOfWorkContext: context,
                    cancellationToken: ct);
                await context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            context.ChangeTracker.Clear();
            throw;
        }
        catch (Exception)
        {
            context.ChangeTracker.Clear();
            // This public operation must not turn a matching address into a distinguishable
            // GraphQL error. The static message contains no participant data or challenge key.
            logger.LogError("Personal-data export request could not be processed.");
        }
    }

    public async Task<bool> ConfirmAsync(string? challengeKey, CancellationToken cancellationToken)
    {
        if (!IsValidChallengeKey(challengeKey))
            return false;

        try
        {
            return await context.Database.CreateExecutionStrategy().ExecuteAsync(cancellationToken, async ct =>
            {
                context.ChangeTracker.Clear();
                await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var key = challengeKey!;
                var keyHash = PersonalDataExportRequest.HashKey(key);
                var request = await context.PersonalDataExportRequests
                    .SingleOrDefaultAsync(candidate => candidate.KeyHash == keyHash, ct);

                if (request is null)
                    return false;

                var now = DateTime.UtcNow;
                if (request.ExpiresAt <= now)
                {
                    request.ClearExpiredChallenge(now);
                    await context.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return false;
                }

                // Authenticate before recording a private interruption. An invalid or expired key
                // can never turn an abandoned challenge into an outstanding verified request.
                var decision = await MailboxReviewService.InspectAsync(context, request.Email, ct);
                if (decision.RequiresReview)
                {
                    if (!request.TryConfirm(key, now)) return false;
                    await MailboxReviewService.StageAsync(context, request.Email, now, ct);
                    if (request.HeldAtUtc is null) throw new InvalidOperationException();
                    await context.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return false;
                }
                if (await EligibleAddressAsync(request.Email, ct) is null)
                {
                    request.ClearForPrivacyErasure();
                    await context.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return false;
                }

                if (!request.TryConfirm(key, now))
                    return false;

                // The verification transition and its ID-only delivery job are one outbox unit of
                // work: a confirmed request can never be committed without a job to deliver it.
                await jobEnqueueService.EnqueuePersonalDataExportDeliveryEmailAsync(
                    new PersonalDataExportDeliveryEmailPayload(request.Id),
                    saveChanges: false,
                    unitOfWorkContext: context,
                    cancellationToken: ct);
                await context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return true;
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            context.ChangeTracker.Clear();
            // Another confirmation consumed the challenge first. It is single-use even under
            // concurrent POSTs, and the public response does not identify which request won.
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            context.ChangeTracker.Clear();
            throw;
        }
        catch (Exception)
        {
            context.ChangeTracker.Clear();
            logger.LogError("Personal-data export confirmation could not be processed.");
            return false;
        }
    }

    private async Task<string?> EligibleAddressAsync(string email, CancellationToken ct)
    {
        var normalized = PrivacyWithdrawalChallenge.NormalizeEmail(email);
        var matches = await ParticipantGroupPrivacyQueries.MatchesAsync(context, normalized, ct);
        var evidence = await ParticipantGroupPrivacyQueries.InspectRecordsAsync(context, normalized, matches, ct);
        return evidence.Conflict ? null : evidence.Address;
    }

    private static bool IsValidChallengeKey(string? key) =>
        key is { Length: 43 }
        && key.All(character =>
            character is >= 'A' and <= 'Z'
                or >= 'a' and <= 'z'
                or >= '0' and <= '9'
                or '-'
                or '_');
}
