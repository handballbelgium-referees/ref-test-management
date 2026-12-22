using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Builds the result email payload from a completed RefTest's current scores.</summary>
public static class ResultEmailPayloadFactory
{
    public static ResultEmailPayload For(RefTest refTest) =>
        new(
            refTest.Id,
            refTest.FullName,
            refTest.Email,
            refTest.QuestionScore ?? 0,
            refTest.AnswerScore ?? 0,
            refTest.QuestionTotal,
            refTest.AnswerTotal ?? 0,
            refTest.Percentage ?? 0,
            [.. refTest.SelectedAnswerIds],
            [.. refTest.WrongQuestionIds],
            [.. refTest.WrongAnswerIds], DeliveryOrigin.Automatic, refTest.CompletedAt, refTest.ResultsSentAt);
}

/// <summary>
/// Completes an in-progress RefTest: scores the answers through the question bank, records the
/// result, and when results go out automatically stages the result email in the same save, so a
/// completed RefTest can never lose the email it owes the participant.
/// </summary>
public sealed class CompleteRefTestHandler(
    IIhfRulesQuestionsService questionsService,
    IRefTestSubscriptionService subscriptionService,
    EmailConfiguration emailConfiguration,
    TimeProvider timeProvider,
    ScoreConfiguration scoreConfiguration)
{
    /// <param name="source">
    /// Who completes the test. Only a participant is held to the time limit; the expiration service
    /// completes overdue tests on the participant's behalf.
    /// </param>
    public async Task<RefTest> HandleAsync(
        RefTest refTest,
        IReadOnlyList<string> selectedAnswerIds,
        string? language,
        RefTestCompletionSource source,
        IRefTestUnitOfWork unitOfWork,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? verifyClaim = null,
        Func<CancellationToken, Task>? commit = null,
        IReadOnlyList<Question>? validatedQuestions = null)
    {
        refTest.EnsureCanComplete(source, timeProvider.GetUtcNow().UtcDateTime);
        RefTest.ValidateQuestions(refTest.NumberOfQuestions, refTest.QuestionIds);
        var questions = validatedQuestions ?? await QuestionSetValidator.LoadAsync(questionsService, refTest.QuestionIds,
            includeNumber: false, includeIsCorrect: true, cancellationToken);
        QuestionSetValidator.ValidateSelections(questions, selectedAnswerIds);
        // The question lookup may outlast a participant deadline or worker lease.
        refTest.EnsureCanComplete(source, timeProvider.GetUtcNow().UtcDateTime);
        if (verifyClaim is not null) await verifyClaim(cancellationToken);
        var score = await questionsService.CalculateScoreAsync(refTest.QuestionIds, selectedAnswerIds, cancellationToken);
        QuestionSetValidator.ValidateScore(questions, selectedAnswerIds, score, scoreConfiguration);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        refTest.Complete(
            score.QuestionScore, score.AnswerScore, score.AnswerTotal, score.Percentage,
            selectedAnswerIds, score.WrongQuestionIds, score.WrongAnswerIds,
            language, source, now);

        if (refTest.SendResultsAutomatically)
        {
            refTest.RecordResultSchedule(now.AddMinutes(emailConfiguration.ScheduledDelayMinutes));
            await unitOfWork.StageResultEmailAsync(
                ResultEmailPayloadFactory.For(refTest), refTest.AutomaticResultDueAt, cancellationToken);
        }

        await (commit ?? unitOfWork.SaveChangesAsync)(cancellationToken);

        await subscriptionService.PublishRefTestCompletedAsync(
            refTest.Id,
            refTest.Status,
            refTest.CompletedAt!.Value,
            refTest.QuestionScore ?? 0,
            refTest.QuestionTotal,
            refTest.AnswerScore ?? 0,
            refTest.AnswerTotal ?? 0,
            refTest.Percentage ?? 0,
            language ?? "",
            refTest.SelectedAnswerIds,
            cancellationToken);

        return refTest;
    }
}
