using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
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
    TimeProvider? timeProvider = null,
    RefTestExpirationConfiguration? configuration = null, ISettingsReader? settings = null) : IJobHandler
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _expirationIfNotStarted =
        (configuration ?? new RefTestExpirationConfiguration()).ExpirationIfNotStarted;

    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (job.Status == JobStatus.Cancelled)
            return;

        var payload = JobPayload.Deserialize<RefTestExpirationPayload>(job, logger);
        try
        {
            await ExpireIfDueAsync(payload, cancellationToken);
        }
        catch (DbUpdateException ex) when (!cancellationToken.IsCancellationRequested &&
            (ex is DbUpdateConcurrencyException || ex.Entries.Any(e => e.Entity is AuditEvent)))
        {
            // A concurrent extension or submission can collide on the unique audit version
            // before the guarded update. Discard the context and decide once from fresh data.
            await ExpireIfDueAsync(payload, cancellationToken);
        }
    }

    private async Task ExpireIfDueAsync(RefTestExpirationPayload payload, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var jobs = new JobEnqueueService(context, tokenProtection, jobEnqueueLogger, _clock);
        var work = new EfRefTestUnitOfWork(context, jobs, _clock);
        var refTest = (await work.GetRefTestsAsync([payload.RefTestId], cancellationToken)).SingleOrDefault();

        if (refTest == null)
        {
            logger.LogWarning("RefTest {Id} not found for expiration job", payload.RefTestId);
            return;
        }

        // The sweep is only a hint. A reschedule, time extension or withdrawal may have
        // committed since selection. A subsequent sweep will pick up the new deadline.
        var now = _clock.GetUtcNow().UtcDateTime;
        var due = refTest.IsExpired(_expirationIfNotStarted, now);
        ServiceLoggerMessages.LogRefTestExpirationCheck(logger, refTest.Id, due, refTest.Status);
        if (!due)
            return;

        switch (payload.Action)
        {
            case RefTestExpirationAction.AutoComplete when refTest.Status == RefTestStatus.InProgress:
            {
                await new CompleteRefTestHandler(ihfRulesQuestionsService, subscriptionService, emailConfiguration, _clock, settings)
                    .HandleAsync(
                        refTest,
                        refTest.SelectedAnswerIds,
                        refTest.Language,
                        RefTestCompletionSource.ExpirationService,
                        work,
                        cancellationToken);

                ServiceLoggerMessages.LogAutoCompleted(logger, refTest.Id);
                break;
            }
            case RefTestExpirationAction.MarkAsExpired when refTest.Status == RefTestStatus.Pending:
                refTest.Expire(now);
                await work.SaveChangesAsync(cancellationToken);
                await subscriptionService.PublishRefTestExpiredAsync(refTest.Id, refTest.Status, now, cancellationToken);
                ServiceLoggerMessages.LogExpired(logger, refTest.Id, refTest.Status);
                break;
        }
    }
}
