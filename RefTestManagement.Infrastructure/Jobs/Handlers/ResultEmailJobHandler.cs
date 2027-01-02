using System.Data;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>A legacy or malformed payload must be cleared without forwarding its contents.</summary>
public sealed class UnboundResultPayloadException() : JobPayloadException();

/// <summary>Render the exact released scope of one durable delivery. Never grade or release from a job.</summary>
public sealed class ResultEmailJobHandler(
    IEmailService emailService,
    IIhfRulesQuestionsService questionsService,
    RefTestManagementContext context,
    IRefTestSubscriptionService subscriptionService,
    ILogger<ResultEmailJobHandler> logger,
    TimeProvider? clock = null,
    IJobEnqueueService? queue = null,
    IDbContextFactory<RefTestManagementContext>? factory = null,
    FeatureAccess? features = null) : IJobHandler
{
    private DateTime Now => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (job.Status is not (JobStatus.Pending or JobStatus.Processing))
            return;

        ResultEmailPayload payload;
        try { payload = JobPayload.Deserialize<ResultEmailPayload>(job, logger); }
        catch (JobPayloadException) { throw new UnboundResultPayloadException(); }
        if (job.JobType != JobType.ResultEmail || payload.RefTestId == Guid.Empty || job.RefTestId != payload.RefTestId ||
            payload.CompletionId == Guid.Empty || payload.Version is not (1 or 2 or 3))
            throw new UnboundResultPayloadException();

        // Isolate the worker's writes so a failed dispatch save cannot hitch a ride on a queue retry.
        await using var owned = factory == null ? null : await factory.CreateDbContextAsync(cancellationToken);
        var db = owned ?? context;
        await RequireCurrentClaimAsync(db, job, Now, cancellationToken);
        if (payload.Version == 1)
        {
            await ReplaceLegacyAsync(db, job, payload, cancellationToken);
            return;
        }

        if (payload.Version == 3)
        {
            if (payload.CompletionId is not { } key || payload.Content is not { } content ||
                content is not (PublicationContent.Score or PublicationContent.FullReview) ||
                payload != ResultEmailPayload.Plan(payload.RefTestId, key, content))
                throw new UnboundResultPayloadException();
            await RecoverPlanAsync(db, job, payload.RefTestId, key, content, cancellationToken);
            return;
        }

        if (payload.IntentId is not { } id || id == Guid.Empty || payload.CompletionId is null ||
            payload.Content is not (PublicationContent.Score or PublicationContent.FullReview))
            throw new UnboundResultPayloadException();

        var intent = await db.ResultDeliveryIntents.FindAsync([id], cancellationToken);
        if (intent == null)
            throw new UnboundResultPayloadException();
        await db.Entry(intent).ReloadAsync(cancellationToken);
        if (db.Entry(intent).State == EntityState.Detached || intent.RefTestId != payload.RefTestId ||
            intent.CompletionKey != payload.CompletionId || intent.Content != payload.Content)
            throw new UnboundResultPayloadException();

        if (intent.Status == ResultDeliveryStatus.Accepted)
        {
            await RecordReceiptAsync(db, intent, cancellationToken);
            return;
        }
        if (intent.Status == ResultDeliveryStatus.InFlight)
        {
            // A reclaimed lease can no longer prove whether the previous handoff reached the provider.
            if (await OtherWorkerAsync(db, job, intent, Now, logger, cancellationToken))
            {
                job.DeferUntil(Now.AddMinutes(1));
                return;
            }
            intent.MarkForReconciliation(Now);
            await db.SaveChangesWithRetryAsync(cancellationToken);
        }
        if (intent.Status == ResultDeliveryStatus.Reconciliation)
            throw new JobPayloadException(DiagnosticCode.DispatchUncertain);
        if (intent.Status != ResultDeliveryStatus.Queued)
            return;
        if (intent.DueAtUtc > Now)
        {
            job.DeferUntil(intent.DueAtUtc);
            return;
        }

        var attempt = await EligibleAsync(db, job, intent, cancellationToken);
        if (attempt == null)
            return;

        // Planning, receipt recovery and supersession above are owed even during a pause.
        // Only a new provider handoff requires dispatch permission.
        if (!await FeatureDispatchPolicy.AllowAsync(job, features, Now, cancellationToken))
            return;

        var outcome = ScoringResults.Verify(true, attempt.Percentage, attempt.ScoringPolicy,
            attempt.Passed, attempt.CompletionId, attempt.AnswerScore, attempt.AnswerTotal);
        if (attempt.QuestionScore is not { } questions || attempt.AnswerScore is not { } points ||
            attempt.AnswerTotal is not { } total || attempt.Percentage is not { } percentage)
            throw new JobPayloadException(DiagnosticCode.ResultIncomplete);

        async Task<bool> IsCurrentAsync(CancellationToken ct)
        {
            var current = await EligibleAsync(db, job, intent, ct);
            if (current == null)
                return false;
            if (current.Version == attempt.Version && current.Email == attempt.Email && current.FullName == attempt.FullName)
                return true;

            // Re-render for the changed recipient, never reuse the prepared message.
            job.DeferUntil(Now);
            return false;
        }

        var dispatched = false;
        var skipped = false;
        async Task<bool> DispatchAsync(CancellationToken ct)
        {
            // A version guard on this row alone cannot serialize two different requests for the
            // same completion. Read the other stages and claim this one in a single transaction.
            dispatched = await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                var ready = await IsCurrentAsync(token)
                    && await FeatureDispatchPolicy.AllowAsync(job, features, Now, token);
                if (ready)
                {
                    intent.StartDispatch(Now);
                    await db.SaveChangesAsync(token);
                    await RequireCurrentClaimAsync(db, job, Now, token);
                }
                await transaction.CommitAsync(token);
                return ready;
            }, ct);
            // No transaction spans the provider call.
            skipped = !dispatched;
            return dispatched;
        }

        bool accepted;
        try
        {
            if (intent.Content == PublicationContent.Score)
                accepted = await emailService.SendRefTestScoreAsync(attempt.Id, attempt.FullName, attempt.Email,
                    questions, points, attempt.QuestionTotal, total, percentage, cancellationToken, outcome,
                    attempt.ScoringPolicy, DispatchAsync);
            else
            {
                var bank = await questionsService.GetQuestionsByIdAsync(attempt.QuestionIds, includeNumber: true,
                    includeIsCorrect: true, randomAnswerOrder: false, cancellationToken: cancellationToken);
                if (!ResultDeliveryPolicy.CompleteReview(attempt, bank))
                    throw new InvalidOperationException("The released review is temporarily incomplete.");
                if (!await IsCurrentAsync(cancellationToken))
                    return;

                accepted = await emailService.SendRefTestResultsAsync(attempt.Id, attempt.FullName, attempt.Email,
                    questions, points, attempt.QuestionTotal, total, percentage, [.. attempt.SelectedAnswerIds],
                    [.. attempt.WrongQuestionIds], [.. attempt.WrongAnswerIds], bank, false, cancellationToken,
                    outcome, attempt.ScoringPolicy, DispatchAsync);
            }
        }
        catch (Exception) when (dispatched)
        {
            // A timeout or shutdown after handoff is not evidence that the provider declined the message.
            intent.MarkForReconciliation(Now);
            await db.SaveChangesWithRetryAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            throw new JobPayloadException(DiagnosticCode.DispatchUncertain);
        }

        if (skipped)
            return;
        if (!dispatched)
            throw new InvalidOperationException("The result provider did not perform a final delivery check.");
        if (!accepted)
        {
            intent.Retry(Now);
            await db.SaveChangesWithRetryAsync(CancellationToken.None);
            throw new EmailException(attempt.Email);
        }

        // Make acceptance durable even if the compatibility indicator or the refresh later fails.
        intent.Accept(Now);
        await db.SaveChangesWithRetryAsync(CancellationToken.None);
        await RecordReceiptAsync(db, intent, cancellationToken);
    }

    /// <summary>Recover scheduling only. The ordinary intent-bound job owns every provider handoff.</summary>
    private async Task RecoverPlanAsync(RefTestManagementContext db, Job job, Guid attemptId, Guid completionKey,
        PublicationContent released, CancellationToken ct)
    {
        async Task<RefTest?> OutstandingAsync(RefTestManagementContext current, CancellationToken token)
        {
            var (attempt, visible) = await ReadAsync(current, attemptId, token);
            if (attempt == null || attempt.PublicationKey != completionKey || visible < released ||
                !attempt.SendResultsAutomatically || attempt.PublicationNeedsReview)
                return null;

            // Replaying a plan must never reactivate a canceled intent or move an existing due date.
            // Content is persisted as text, so a database ordering comparison would invert these stages.
            if (await current.ResultDeliveryIntents.AsNoTracking().AnyAsync(d => d.CompletionKey == completionKey &&
                d.RequestId == Guid.Empty && (d.Content == visible || d.Content == PublicationContent.FullReview), token))
                return null;
            return attempt;
        }

        if (await OutstandingAsync(db, ct) == null)
            return;
        var jobs = queue ?? throw new InvalidOperationException("Result queue is unavailable.");
        int delay;
        try
        {
            delay = await jobs.GetResultDelayMinutesAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // An outage is not a failed delivery attempt. Leave the scheduling obligation pending.
            job.DeferUntil(Now.AddMinutes(1));
            return;
        }

        // A release, withdrawal or competing recovery can commit while the settings read is pending.
        // Re-read under the same transaction that inserts both the intent and its dispatch job.
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var owned = factory == null ? null : await factory.CreateDbContextAsync(token);
            var current = owned ?? db;
            await using var transaction = await current.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            await RequireCurrentClaimAsync(current, job, Now, token);
            var attempt = await OutstandingAsync(current, token);
            if (attempt == null)
                return;
            var work = new EfRefTestUnitOfWork(current, jobs, clock);
            await ResultDeliveryPolicy.StageAsync(attempt, work, Now, null, token, delay);
            await RequireCurrentClaimAsync(current, job, Now, token);
            await current.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }, ct);
    }

    private async Task<RefTest?> EligibleAsync(RefTestManagementContext db, Job job,
        ResultDeliveryIntent intent, CancellationToken ct)
    {
        await RequireCurrentClaimAsync(db, job, Now, ct);
        await db.Entry(intent).ReloadAsync(ct);
        if (db.Entry(intent).State == EntityState.Detached || intent.Status != ResultDeliveryStatus.Queued)
            return null;

        var (attempt, visible) = await ReadAsync(db, intent.RefTestId, ct);
        if (attempt == null || attempt.PublicationKey != intent.CompletionKey || visible < intent.Content ||
            intent.IsAutomatic && (!attempt.SendResultsAutomatically || attempt.PublicationNeedsReview))
        {
            intent.Cancel(Now);
            await db.SaveChangesWithRetryAsync(ct);
            return null;
        }

        var others = await db.ResultDeliveryIntents.AsNoTracking().Where(d =>
            d.CompletionKey == intent.CompletionKey && d.Id != intent.Id &&
            (d.Status == ResultDeliveryStatus.Accepted || d.Status == ResultDeliveryStatus.InFlight ||
             d.Status == ResultDeliveryStatus.Reconciliation)).ToListAsync(ct);
        if (others.Any(d => d.Content >= intent.Content && d.Status == ResultDeliveryStatus.Accepted &&
            (intent.IsAutomatic || d.Content > intent.Content)) ||
            intent.IsAutomatic && intent.Content == PublicationContent.Score && visible == PublicationContent.FullReview)
        {
            if (intent.IsAutomatic && intent.Content == PublicationContent.Score)
                intent.Supersede(Now);
            else
                intent.Cancel(Now);
            await db.SaveChangesWithRetryAsync(ct);
            return null;
        }

        if (others.Any(d => d.Status == ResultDeliveryStatus.Reconciliation))
            throw new JobPayloadException(DiagnosticCode.DispatchUncertain);
        if (others.FirstOrDefault(d => d.Status == ResultDeliveryStatus.InFlight) is { } pending)
        {
            if (!await OtherWorkerAsync(db, job, pending, Now, logger, ct))
            {
                var previous = await db.ResultDeliveryIntents.FindAsync([pending.Id], ct);
                if (previous != null)
                {
                    await db.Entry(previous).ReloadAsync(ct);
                    if (previous.Status == ResultDeliveryStatus.InFlight)
                    {
                        previous.MarkForReconciliation(Now);
                        await db.SaveChangesWithRetryAsync(ct);
                        throw new JobPayloadException(DiagnosticCode.DispatchUncertain);
                    }
                }
            }
            job.DeferUntil(Now.AddMinutes(1));
            return null;
        }

        return attempt;
    }

    /// <summary>A final lease failure gets no further worker pass. Preserve ambiguous handoffs for staff.</summary>
    /// <returns>True only when this call committed the transition to reconciliation.</returns>
    public static Task<bool> ReconcileFailedJobAsync(IDbContextFactory<RefTestManagementContext> factory,
        Guid jobId, DateTime now, ILogger logger, CancellationToken ct) =>
        TryReconcileFailedJobAsync(factory, jobId, now, logger, ct, originalIntent: null);

    private static async Task<bool> TryReconcileFailedJobAsync(IDbContextFactory<RefTestManagementContext> factory,
        Guid jobId, DateTime now, ILogger logger, CancellationToken ct, (Guid Id, long Version)? originalIntent)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await db.Jobs.SingleOrDefaultAsync(j => j.Id == jobId &&
            j.JobType == JobType.ResultEmail && j.Status == JobStatus.Failed, ct);
        if (job == null)
            return false;

        ResultEmailPayload payload;
        try { payload = JobPayload.Deserialize<ResultEmailPayload>(job, logger); }
        catch (JobPayloadException) { return false; }
        if (payload.Version != 2 || payload.RefTestId != job.RefTestId || payload.IntentId is not { } id)
            return false;
        var intent = await db.ResultDeliveryIntents.SingleOrDefaultAsync(i => i.Id == id &&
            i.RefTestId == payload.RefTestId && i.CompletionKey == payload.CompletionId &&
            i.Content == payload.Content, ct);
        if (intent == null || intent.Status is not (ResultDeliveryStatus.Queued or ResultDeliveryStatus.InFlight
                or ResultDeliveryStatus.Reconciliation) ||
            originalIntent is { } original && original != (intent.Id, intent.Version) ||
            await OtherWorkerAsync(db, job, intent, now, logger, ct, includePending: true))
            return false;

        // Shutdown can interrupt the worker after it records the handoff but before the
        // queue save. The existing reconciliation is already authoritative in that case.
        var uncertain = intent.Status is ResultDeliveryStatus.InFlight or ResultDeliveryStatus.Reconciliation;
        var intentVersion = intent.Version;
        if (uncertain)
        {
            if (intent.Status == ResultDeliveryStatus.InFlight)
                intent.MarkForReconciliation(now);
            job.RecordDispatchUncertainty();
        }
        else
            intent.Cancel(now);
        try
        {
            // The diagnostic must never outlive a losing intent transition.
            await db.SaveChangesWithRetryAsync(ct);
            return uncertain;
        }
        catch (DbUpdateConcurrencyException conflict) when (uncertain && originalIntent is null &&
            conflict.Entries.Count > 0 && conflict.Entries.All(entry => ReferenceEquals(entry.Entity, job)))
        {
            // A job-only version change can roll back the entire save. Recheck the failed job,
            // binding and other claims once in a fresh context, never replacing a newer intent.
            return await TryReconcileFailedJobAsync(factory, jobId, now, logger, ct, (id, intentVersion));
        }
        catch (DbUpdateConcurrencyException)
        {
            // A newer intent transition, including a late provider acknowledgement, wins.
            return false;
        }
    }

    private static async Task<bool> OtherWorkerAsync(RefTestManagementContext db, Job job, ResultDeliveryIntent intent,
        DateTime now, ILogger logger, CancellationToken ct, bool includePending = false)
    {
        var claims = await db.Jobs.AsNoTracking().Where(j => j.Id != job.Id && j.JobType == JobType.ResultEmail &&
            j.RefTestId == job.RefTestId && (j.Status == JobStatus.Processing && j.LockedUntil > now ||
                includePending && j.Status == JobStatus.Pending)).ToListAsync(ct);
        // A different stage's lease does not prove that the prior dispatch is still being processed.
        foreach (var claim in claims)
        {
            try
            {
                var payload = JobPayload.Deserialize<ResultEmailPayload>(claim, logger);
                if (payload.Version == 2 && payload.IntentId == intent.Id && payload.RefTestId == intent.RefTestId &&
                    payload.CompletionId == intent.CompletionKey && payload.Content == intent.Content)
                    return true;
            }
            catch (JobPayloadException)
            {
                // The worker owning that claim will quarantine it.
            }
        }
        return false;
    }

    private async Task<(RefTest? Attempt, PublicationContent Visible)> ReadAsync(
        RefTestManagementContext db, Guid id, CancellationToken ct)
    {
        var attempt = await db.RefTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);
        if (attempt == null || string.IsNullOrWhiteSpace(attempt.Email))
            return (null, PublicationContent.None);
        var now = Now;
        if (attempt.ExamSessionEntryId is not { } entryId)
            return (attempt, ResultDeliveryPolicy.Visible(attempt, null, false, now));

        var session = await (from entry in db.ExamSessionEntries
                             join sitting in db.ExamSessions on entry.SessionId equals sitting.Id
                             where entry.Id == entryId && entry.Disposition == ExamEntryDisposition.Active &&
                                   entry.Failure == null
                             select new { sitting.PublicationCycle, sitting.PublicationClosedAtUtc }).SingleOrDefaultAsync(ct);
        return (attempt, ResultDeliveryPolicy.Visible(attempt, session?.PublicationCycle, session?.PublicationClosedAtUtc <= now, now));
    }

    private async Task ReplaceLegacyAsync(RefTestManagementContext db, Job job, ResultEmailPayload payload, CancellationToken ct)
    {
        var (attempt, visible) = await ReadAsync(db, payload.RefTestId, ct);
        if (attempt == null || visible == PublicationContent.None || attempt.PublicationKey is not { } key ||
            attempt.ScorePublicationTrigger != PublicationTrigger.Adoption || attempt.PublicationNeedsReview ||
            payload.CompletedAt == default || payload.IntentId != null || payload.Content != null ||
            payload.CompletionId != attempt.CompletionId ||
            (payload.CompletionId == null && (attempt.ScoringPolicy != null || attempt.CompletedAt != payload.CompletedAt)) ||
            attempt.QuestionScore != payload.QuestionScore || attempt.QuestionTotal != payload.TotalQuestions ||
            attempt.AnswerScore != payload.AnswerScore || attempt.AnswerTotal != payload.AnswerTotal ||
            attempt.Percentage != payload.Percentage)
            throw new UnboundResultPayloadException();

        if (attempt.ResultsSentAt.HasValue ||
            await db.ResultDeliveryIntents.AnyAsync(d => d.CompletionKey == key, ct))
            return;
        // Legacy sends did not persist a provider reservation. Replacing a retry or an
        // abandoned claim would generate a fresh provider key for a possibly accepted email.
        if (job.Attempts != 0 || job.Reclaimed)
        {
            job.RetireDelivery(JobDisposition.ReconciliationRequired, Now);
            return;
        }
        // V1 did not distinguish an explicit request from an automatic notification.
        if (!attempt.SendResultsAutomatically)
            throw new UnboundResultPayloadException();

        // A v1 job has no authority to release answers. The replacement uses only the adopted scope.
        var intent = new ResultDeliveryIntent(attempt.Id, key, visible, Now, DateTime.SpecifyKind(job.ExecuteAfter, DateTimeKind.Utc));
        db.ResultDeliveryIntents.Add(intent);
        await (queue ?? throw new InvalidOperationException("Result queue is unavailable."))
            .EnqueueResultEmailAsync(ResultEmailPayloadFactory.For(intent), intent.DueAtUtc,
                saveChanges: false, unitOfWorkContext: db, cancellationToken: ct);
        await RequireCurrentClaimAsync(db, job, Now, ct);
        await db.SaveChangesWithRetryAsync(ct);
    }

    private async Task RecordReceiptAsync(RefTestManagementContext db, ResultDeliveryIntent intent, CancellationToken ct)
    {
        var saved = await db.RefTests.FindAsync([intent.RefTestId], ct);
        if (saved == null)
            return;
        await db.Entry(saved).ReloadAsync(ct);
        if (db.Entry(saved).State == EntityState.Detached || saved.IsAnonymized ||
            saved.PublicationKey != intent.CompletionKey || saved.ResultsSentAt >= intent.AcceptedAtUtc)
            return;

        saved.SendResults(intent.AcceptedAtUtc!.Value);
        await db.SaveChangesWithRetryAsync(ct);
        await subscriptionService.PublishResultSentAsync(saved.Id, saved.ResultsSentAt!.Value, ct);
    }

    internal static async Task RequireCurrentClaimAsync(
        RefTestManagementContext context, Job job, DateTime now, CancellationToken ct)
    {
        // Lost work must be retried, not acknowledged as an obsolete delivery.
        if (job.Status != JobStatus.Processing ||
            !await context.Jobs.AsNoTracking().AnyAsync(j => j.Id == job.Id && j.Version == job.Version &&
                j.RefTestId == job.RefTestId && j.JobType == job.JobType &&
                j.Status == JobStatus.Processing && j.LockedUntil > now, ct))
            throw new InvalidOperationException("The email delivery claim expired or changed.");
    }
}
