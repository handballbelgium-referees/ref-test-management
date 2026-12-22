using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>
/// Closes out a RefTest that has reached its deadline, either by auto-completing an attempt already
/// in progress or by expiring one never started.
/// </summary>
/// <remarks>
/// This handler uses <see cref="IDbContextFactory{TContext}"/> rather than the scoped context. The
/// auto-complete path runs the same completion use case participants do, which tracks a graph of its
/// own, and it must not share a change tracker with the worker loop that owns the job row.
/// The enqueue service is built on this same context so completion and its result-email outbox row
/// commit together.
/// </remarks>
public sealed class RefTestExpirationJobHandler(
    IDbContextFactory<RefTestManagementContext> contextFactory,
    IRefTestSubscriptionService subscriptionService,
    IIhfRulesQuestionsService ihfRulesQuestionsService,
    EmailConfiguration emailConfiguration,
    IRefTestInvitationTokenProtection tokenProtection,
    ILogger<RefTestExpirationJobHandler> logger,
    ILogger<JobEnqueueService> jobEnqueueLogger,
    ScoreConfiguration scoreConfiguration,
    TimeProvider? timeProvider = null,
    RefTestExpirationConfiguration? expiration = null) : IJobHandler
{
    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        var payload = JobPayload.Deserialize<RefTestExpirationPayload>(job, logger);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);

        // Load the specific RefTest
        var refTest = await context.RefTests
            .FirstOrDefaultAsync(rt => rt.Id == payload.RefTestId, cancellationToken);

        if (refTest == null)
        {
            logger.LogWarning("RefTest {Id} not found for expiration job", payload.RefTestId);
            return;
        }

        // Skip if already completed, expired, or its consent has been withdrawn
        if (refTest.Status == RefTestStatus.Completed || refTest.Status == RefTestStatus.Expired ||
            refTest.IsAnonymized)
        {
            logger.LogDebug(
                "RefTest {Id} already in status {Status} or anonymized ({IsAnonymized}), skipping",
                refTest.Id, refTest.Status, refTest.IsAnonymized);
            return;
        }

        // A reset may keep the same token. Require the exact row observed by the producer.
        // Legacy and superseded jobs are replaced by the next sweep if still due.
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var window = (expiration ?? new RefTestExpirationConfiguration()).ExpirationIfNotStarted;
        if (payload.ObservedVersion != refTest.Version || !refTest.IsExpired(window, now))
        {
            logger.LogInformation("Skipped obsolete expiration job {JobId}", job.Id);
            return;
        }

        // Jobs claimed before a reset, cancellation or lease recovery no longer own the work.
        // Older unkeyed queue rows are retired and replaced by the next due sweep.
        async Task VerifyClaimAsync(CancellationToken ct)
        {
            var current = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            if (job.ActiveExpirationKey is null || !await context.Jobs.AsNoTracking().AnyAsync(
                    j => j.Id == job.Id && j.Version == job.Version && j.Status == JobStatus.Processing
                        && j.ActiveExpirationKey == job.ActiveExpirationKey && j.LockedUntil > current
                        && context.RefTests.Any(t => t.Id == refTest.Id && t.Version == refTest.Version), ct))
                throw new DbUpdateConcurrencyException("Expiration claim or assessment version changed.");
        }

        ServiceLoggerMessages.LogRefTestExpirationCheck(logger, refTest.Id, true, refTest.Status);

        try
        {
            var checkClaim = job.Status == JobStatus.Processing || job.ActiveExpirationKey is not null;
            if (checkClaim) await VerifyClaimAsync(cancellationToken);
            switch (payload.Action)
            {
                case RefTestExpirationAction.AutoComplete when refTest.Status == RefTestStatus.InProgress:
                {
                    var jobEnqueueService = new JobEnqueueService(context, tokenProtection, jobEnqueueLogger, timeProvider);
                    await new CompleteRefTestHandler(
                            ihfRulesQuestionsService, subscriptionService, emailConfiguration,
                            timeProvider ?? TimeProvider.System, scoreConfiguration)
                        .HandleAsync(
                            refTest,
                            refTest.SelectedAnswerIds,
                            refTest.Language,
                            RefTestCompletionSource.ExpirationService,
                            new EfRefTestUnitOfWork(context, jobEnqueueService),
                            cancellationToken,
                            checkClaim ? VerifyClaimAsync : null);

                    ServiceLoggerMessages.LogAutoCompleted(logger, refTest.Id);
                    break;
                }
                case RefTestExpirationAction.MarkAsExpired:
                    if (refTest.Status != RefTestStatus.Pending)
                    {
                        logger.LogWarning(
                            "Ignoring MarkAsExpired for RefTest {Id} in status {Status}",
                            refTest.Id,
                            refTest.Status);
                        break;
                    }

                    refTest.Expire(now);
                    await context.SaveChangesWithRetryAsync(cancellationToken);

                    // Publish subscription event
                    await subscriptionService.PublishRefTestExpiredAsync(
                        refTest.Id,
                        refTest.Status,
                        now,
                        cancellationToken);

                    ServiceLoggerMessages.LogExpired(logger, refTest.Id, refTest.Status);
                    break;
                case RefTestExpirationAction.AutoComplete:
                    logger.LogWarning(
                        "Ignoring AutoComplete for RefTest {Id} in status {Status}",
                        refTest.Id,
                        refTest.Status);
                    break;
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            // An edit or submission won during scoring. The save (including mail) rolled back.
            // Never reapply the previous score to a freshly loaded attempt.
            logger.LogInformation("Expiration superseded for job {JobId}", job.Id);
        }
        catch (Exception ex)
        {
            ServiceLoggerMessages.LogAutoCompleteFailed(logger, ex, refTest.Id);
            throw; // Re-throw so the job can be retried
        }
    }
}
