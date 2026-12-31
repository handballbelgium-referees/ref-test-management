using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>
/// Sends a participant their result breakdown and records that it went out.
/// </summary>
public sealed class ResultEmailJobHandler(
    IEmailService emailService,
    IIhfRulesQuestionsService questionsService,
    RefTestManagementContext context,
    IRefTestSubscriptionService subscriptionService,
    ILogger<ResultEmailJobHandler> logger,
    TimeProvider? clock = null) : IJobHandler
{
    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (job.Status is not (JobStatus.Pending or JobStatus.Processing))
            return;

        var payload = JobPayload.Deserialize<ResultEmailPayload>(job, logger);
        if (payload.Version != 1 || payload.RefTestId == Guid.Empty || job.RefTestId != payload.RefTestId ||
            payload.CompletedAt == default || payload.CompletionId == Guid.Empty)
            throw new JobPayloadException("Unverifiable result delivery. Regenerate it from the stored result.");

        var attempt = await LoadAsync(job, payload, cancellationToken);
        if (attempt is null)
            return;
        var outcome = ScoringResults.Verify(true, attempt.Percentage, attempt.ScoringPolicy,
            attempt.Passed, attempt.CompletionId, attempt.AnswerScore, attempt.AnswerTotal);

        // Fetch review questions only for the same eligible completion as the queued work.
        var questions = await questionsService.GetQuestionsByIdAsync(attempt.QuestionIds, includeNumber: true,
            includeIsCorrect: true, randomAnswerOrder: false, cancellationToken: cancellationToken);

        var skipped = false;
        async Task<bool> StillDeliverableAsync(CancellationToken ct)
        {
            var current = await LoadAsync(job, payload, ct);
            skipped = current is null || current.Version != attempt.Version;
            return !skipped;
        }

        if (!await StillDeliverableAsync(cancellationToken))
            return;
        ServiceLoggerMessages.LogSendingResultEmail(logger, attempt.Id);
        var accepted = await emailService.SendRefTestResultsAsync(attempt.Id, attempt.FullName, attempt.Email,
            payload.QuestionScore, payload.AnswerScore, payload.TotalQuestions, payload.AnswerTotal,
            payload.Percentage, [.. attempt.SelectedAnswerIds], [.. attempt.WrongQuestionIds],
            [.. attempt.WrongAnswerIds], questions, false, cancellationToken, outcome, attempt.ScoringPolicy,
            StillDeliverableAsync);
        if (skipped)
            return;
        if (!accepted)
            throw new EmailException(attempt.Email);

        // Provider acceptance can race a reset. Never mark the replacement completion sent.
        var saved = await context.RefTests.FindAsync([attempt.Id], cancellationToken);
        if (saved is null)
            return;
        await context.Entry(saved).ReloadAsync(cancellationToken);
        if (context.Entry(saved).State == EntityState.Detached || !Matches(saved, payload))
            return;

        saved.SendResults();
        await context.SaveChangesWithRetryAsync(cancellationToken);
        await subscriptionService.PublishResultSentAsync(saved.Id, saved.ResultsSentAt!.Value, cancellationToken);
    }

    private async Task<RefTest?> LoadAsync(Job job, ResultEmailPayload payload, CancellationToken ct)
    {
        // A claim can be cancelled or superseded during PDF rendering. Do not rely on tracked state.
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (job.Status == JobStatus.Processing)
            await RequireCurrentClaimAsync(context, job, now, ct);
        var current = await context.RefTests.AsNoTracking().SingleOrDefaultAsync(t =>
            t.Id == payload.RefTestId &&
            (t.ExamSessionEntryId == null || context.ExamSessionEntries.Any(e =>
                e.Id == t.ExamSessionEntryId && e.Disposition == ExamEntryDisposition.Active)) &&
            context.Jobs.Any(j => j.Id == job.Id && j.RefTestId == t.Id && j.Version == job.Version &&
                j.Status == job.Status), ct);
        return current is not null && Matches(current, payload) ? current : null;
    }

    internal static async Task RequireCurrentClaimAsync(
        RefTestManagementContext context, Job job, DateTime now, CancellationToken ct)
    {
        // Lost work must be retried, not acknowledged as an obsolete delivery.
        if (!await context.Jobs.AsNoTracking().AnyAsync(j => j.Id == job.Id && j.Version == job.Version &&
                j.Status == JobStatus.Processing && j.LockedUntil > now, ct))
            throw new InvalidOperationException("The email delivery claim expired or changed.");
    }

    private static bool Matches(RefTest attempt, ResultEmailPayload payload) =>
        !attempt.IsAnonymized && attempt.Status == RefTestStatus.Completed && attempt.CompletedAt.HasValue &&
        attempt.CompletionId == payload.CompletionId &&
        // A manually regenerated historical result has no completion key. Bind its original timestamp too.
        (payload.CompletionId.HasValue || (attempt.ScoringPolicy == null && attempt.CompletedAt == payload.CompletedAt)) &&
        attempt.QuestionScore == payload.QuestionScore && attempt.QuestionTotal == payload.TotalQuestions &&
        attempt.AnswerScore == payload.AnswerScore && attempt.AnswerTotal == payload.AnswerTotal &&
        attempt.Percentage == payload.Percentage;
}
