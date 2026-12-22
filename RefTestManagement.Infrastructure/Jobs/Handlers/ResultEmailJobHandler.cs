using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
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
    ILogger<ResultEmailJobHandler> logger) : IJobHandler
{
    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        var version = job.Version;
        async Task<bool> OwnsJobAsync()
        {
            var entry = context.Entry(job);
            await entry.ReloadAsync(cancellationToken);
            if (entry.State != EntityState.Detached && job.Version == version &&
                job.Status is JobStatus.Pending or JobStatus.Processing) return true;
            entry.State = EntityState.Detached;
            return false;
        }

        if (!await OwnsJobAsync()) return;
        var payload = JobPayload.Deserialize<ResultEmailPayload>(job, logger);
        if (payload.Origin == DeliveryOrigin.Legacy || payload.Completion == null)
        {
            job.MarkAsPermanentlyFailed("Legacy delivery needs review");
            return;
        }
        var refTest = await context.RefTests.FirstOrDefaultAsync(r => r.Id == payload.RefTestId, cancellationToken);
        bool Eligible() => refTest != null && context.Entry(refTest).State != EntityState.Detached
            && !refTest.IsAnonymized && refTest.Status == RefTestStatus.Completed
            && payload.MatchesPriorDelivery(refTest.ResultsSentAt)
            && payload.MatchesCompletion(refTest.CompletedAt) && refTest.Email == payload.Email
            && (payload.Origin == DeliveryOrigin.Manual || (refTest.SendResultsAutomatically && !refTest.ResultsSentAt.HasValue));
        if (refTest != null) await context.Entry(refTest).ReloadAsync(cancellationToken);
        if (refTest == null || !Eligible())
        {
            job.Cancel("Result no longer eligible");
            return;
        }

        // Get ALL questions with correct answers (not just the wrong ones)
        var questionsWithCorrectAnswers = await questionsService.GetQuestionsByIdAsync(
            refTest.QuestionIds,
            includeNumber: true,
            includeIsCorrect: true,
            randomAnswerOrder: false,
            cancellationToken: cancellationToken);

        // The question lookup may outlive the claim or the attempt.
        if (!await OwnsJobAsync()) return;
        await context.Entry(refTest).ReloadAsync(cancellationToken);
        if (!Eligible())
        {
            job.Cancel("Result no longer eligible");
            return;
        }
        if (payload.Origin == DeliveryOrigin.Automatic)
        {
            await EfRefTestUnitOfWork.RecoverResultScheduleAsync(context, refTest, cancellationToken);
            if (refTest.AutomaticResultDueAt != job.ExecuteAfter)
            {
                job.MarkAsPermanentlyFailed("Result schedule needs review");
                return;
            }
        }
        refTest.ReserveMailDispatch(job.Id);
        await context.SaveChangesWithRetryAsync(cancellationToken);
        ServiceLoggerMessages.LogSendingResultEmail(logger, payload.RefTestId);
        var wasAccepted = await emailService.SendRefTestResultsAsync(
            payload.RefTestId,
            payload.Name,
            payload.Email,
            payload.QuestionScore,
            payload.AnswerScore,
            payload.TotalQuestions,
            payload.AnswerTotal,
            payload.Percentage,
            payload.SelectedAnswerIds,
            payload.WrongQuestionIds,
            payload.WrongAnswerIds,
            questionsWithCorrectAnswers,
            scheduleEmail: false,
            cancellationToken); // Already scheduled via the job system
        refTest.ReleaseMailDispatch(job.Id);
        if (!wasAccepted)
        {
            await context.SaveChangesWithRetryAsync(cancellationToken);
            throw new EmailException(payload.Email);
        }

        // Mark the RefTest results as sent
        refTest.SendResults();
        await EfJobQueueStore.CommitAcceptanceAsync(context, job, refTest.ResultsSentAt!.Value, cancellationToken);

        // Publish subscription event
        await subscriptionService.PublishResultSentAsync(
            refTest.Id,
            refTest.ResultsSentAt!.Value,
            cancellationToken);
    }
}
