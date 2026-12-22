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

public enum ExpirationOutcome { Committed, Obsolete, LostClaim }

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
    RefTestExpirationConfiguration? expiration = null,
    BackgroundJobConfiguration? jobs = null) : IJobHandler
{
    public async Task HandleAsync(Job job, CancellationToken cancellationToken) =>
        await ProcessClaimAsync(job, cancellationToken);

    public async Task<ExpirationOutcome> ProcessClaimAsync(Job job, CancellationToken cancellationToken)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var payload = JobPayload.Deserialize<RefTestExpirationPayload>(job, logger);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var commit = new ExpirationCommit(context, job, clock, jobs);
        if (job.Status != JobStatus.Processing) return ExpirationOutcome.LostClaim;
        if (payload.ObservedVersion is not { } version || job.RefTestId != payload.RefTestId ||
            job.ActiveExpirationKey != Job.ExpirationKey(payload.RefTestId, version, (int)payload.Action))
            return await commit.RetireAsync(cancellationToken);

        var refTest = await context.RefTests.SingleOrDefaultAsync(t => t.Id == payload.RefTestId, cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        var window = (expiration ?? new RefTestExpirationConfiguration()).ExpirationIfNotStarted;
        var reserved = refTest?.PendingSubmissionId == job.Id && payload.Action == RefTestExpirationAction.AutoComplete;
        if (refTest == null || refTest.IsAnonymized ||
            !reserved && (refTest.Version != version || !refTest.IsExpired(window, now)))
            return await commit.RetireAsync(cancellationToken);

        using var trace = payload.Action == RefTestExpirationAction.AutoComplete
            ? ScoringDiagnostics.StartClaim(job, "worker") : null;
        Task Verify(CancellationToken ct) => commit.VerifyAsync(refTest.Id, refTest.Version, ct);
        try
        {
            await Verify(cancellationToken);
            switch (payload.Action)
            {
                case RefTestExpirationAction.AutoComplete when refTest.Status == RefTestStatus.InProgress:
                    var enqueue = new JobEnqueueService(context, tokenProtection, jobEnqueueLogger, clock);
                    await new CompleteRefTestHandler(ihfRulesQuestionsService, subscriptionService,
                            emailConfiguration, clock, scoreConfiguration)
                        .HandleAsync(refTest, refTest.SelectedAnswerIds, refTest.Language,
                            RefTestCompletionSource.ExpirationService, new EfRefTestUnitOfWork(context, enqueue),
                            cancellationToken, token => commit.VerifyScoreAsync(refTest.Id, refTest.Version, reserved, token),
                            commit.SaveScoreAsync);
                    ScoringDiagnostics.Record("published");
                    ServiceLoggerMessages.LogAutoCompleted(logger, refTest.Id);
                    break;
                case RefTestExpirationAction.MarkAsExpired when refTest.Status == RefTestStatus.Pending:
                    refTest.Expire(now);
                    await commit.SaveAsync(cancellationToken);
                    await subscriptionService.PublishRefTestExpiredAsync(
                        refTest.Id, refTest.Status, now, cancellationToken);
                    ServiceLoggerMessages.LogExpired(logger, refTest.Id, refTest.Status);
                    break;
                default:
                    return await commit.RetireAsync(cancellationToken);
            }
        }
        catch (Exception) when (commit.Committed)
        {
            logger.LogWarning("Check publication after expiration commit for job {JobId}", job.Id);
        }
        catch (ExpirationClaimLostException)
        {
            return ExpirationOutcome.LostClaim;
        }
        catch (DbUpdateConcurrencyException)
        {
            // An unrelated edit may advance the version without invalidating frozen answers.
            // Keep the same job retryable in that case, even after the participant deadline.
            if (reserved && await context.RefTests.AnyAsync(t => t.Id == payload.RefTestId &&
                    t.PendingSubmissionId == job.Id && !t.IsAnonymized, cancellationToken)) throw;
            // A reset, edit or withdrawal won. Never save this tracked result again.
            return await commit.RetireAsync(cancellationToken);
        }
        return ExpirationOutcome.Committed;
    }
}
