using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Bind new jobs to a durable delivery. Only the legacy reader needs the former grade snapshot.</summary>
public static class ResultEmailPayloadFactory
{
    public static ResultEmailPayload For(ResultDeliveryIntent intent) => new(intent.RefTestId, 2,
        intent.CompletionKey, default, 0, 0, 0, 0, 0, intent.Id, intent.Content);

    public static ResultEmailPayload For(RefTest refTest)
    {
        if (refTest.IsAnonymized || refTest.Status != RefTestStatus.Completed ||
            refTest.CompletedAt is not { } completed || refTest.QuestionScore is not { } questions ||
            refTest.AnswerScore is not { } points || refTest.AnswerTotal is not > 0 ||
            refTest.Percentage is not { } percentage)
            throw new InvalidRefTestStatusException("A completed result is required for delivery.");

        ScoringResults.Verify(true, percentage, refTest.ScoringPolicy, refTest.Passed, refTest.CompletionId,
            points, refTest.AnswerTotal);
        return new(refTest.Id, 1, refTest.CompletionId, completed, questions, points, refTest.QuestionTotal,
            refTest.AnswerTotal.Value, percentage);
    }
}

/// <summary>
/// Request-local inputs and grading result. A concurrent change to another roster member can
/// require a new transaction without invalidating the grade for this exact submission.
/// </summary>
public sealed class CompletionSubmission(RefTest attempt, IReadOnlyList<string> answers, string? language,
    RefTestCompletionSource source)
{
    private readonly Guid _attemptId = attempt.Id;
    private readonly long _version = attempt.Version;
    private readonly Guid? _entryId = attempt.ExamSessionEntryId;

    internal IReadOnlyList<string> Answers { get; } = answers.ToArray();
    internal string? Language { get; } = language;
    internal RefTestCompletionSource Source { get; } = source;
    internal ScoreCalculation? Grade { get; set; }
    public Guid? SessionId { get; internal set; }

    internal bool Matches(RefTest current) =>
        current.Id == _attemptId && current.Version == _version && current.ExamSessionEntryId == _entryId;
}

/// <summary>
/// Scores an in-progress RefTest through the question bank. The grade, immediate releases and
/// any owed notification are recorded together before publishing a subscription update.
/// </summary>
public sealed class CompleteRefTestHandler(
    IIhfRulesQuestionsService questionsService,
    IRefTestSubscriptionService subscriptionService,
    EmailConfiguration emailConfiguration,
    TimeProvider timeProvider, ISettingsReader? settings = null)
{
    /// <param name="source">
    /// Who completes the test. Only a participant is held to the time limit; the expiration service
    /// completes overdue tests on the participant's behalf.
    /// </param>
    public Task<RefTest> HandleAsync(
        RefTest refTest,
        IReadOnlyList<string> selectedAnswerIds,
        string? language,
        RefTestCompletionSource source,
        IRefTestUnitOfWork unitOfWork,
        CancellationToken cancellationToken) =>
        HandleAsync(refTest, new CompletionSubmission(refTest, selectedAnswerIds, language, source),
            unitOfWork, cancellationToken);

    public async Task<RefTest> HandleAsync(RefTest refTest, CompletionSubmission submission,
        IRefTestUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        var session = await unitOfWork.GetPublicationSessionAsync(refTest, cancellationToken);
        if (!submission.Matches(refTest) || submission.Grade is not null && submission.SessionId != session?.Id)
            throw new InvalidRefTestStatusException("The attempt changed. Reload before submitting again.");
        if (refTest.Status != RefTestStatus.InProgress)
            throw new InvalidRefTestStatusException(refTest.Status, RefTestStatus.InProgress);

        var policy = refTest.ScoringPolicy ?? throw new ScoringUnavailableException();
        if (refTest.PublicationPolicy is not { } publication || publication.InSession != (session is not null) ||
            session is { Settings.PublicationPolicy: null } || session?.PublicationClosedAtUtc is not null)
            throw new PublicationException(PublicationError.Invalid);
        submission.SessionId = session?.Id;
        var score = submission.Grade ??= await questionsService.CalculateScoreAsync(
            refTest.QuestionIds, submission.Answers, policy, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        refTest.Complete(score.QuestionScore, score.AnswerScore, score.AnswerTotal, score.Percentage,
            submission.Answers, score.WrongQuestionIds, score.WrongAnswerIds, submission.Language, submission.Source, now);

        try
        {
            int? delayMinutes = emailConfiguration.ScheduledDelayMinutes;
            if (settings != null && refTest.SendResultsAutomatically)
            {
                try
                {
                    delayMinutes = (await settings.ReadAsync(cancellationToken)).Values.DelayMinutes;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // A settings outage must not cost a participant their submission.
                    delayMinutes = null;
                }
            }

            var decision = await ApplyPublication.ApplyWithDelayAsync(refTest, session, PublicationAction.Automatic,
                now, delayMinutes, unitOfWork, cancellationToken);
            if (decision.Block is PublicationBlock.InvalidState or PublicationBlock.Inactive)
                throw new PublicationException(PublicationError.Invalid);
            session?.TouchPublication(now);
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // A later operation on the same context must not commit an abandoned grade or release.
            await unitOfWork.DiscardChangesAsync(refTest, CancellationToken.None);
            throw;
        }

        await subscriptionService.PublishRefTestCompletedAsync(
            refTest.Id,
            refTest.Status,
            refTest.CompletedAt!.Value,
            score.QuestionScore,
            refTest.QuestionTotal,
            score.AnswerScore,
            score.AnswerTotal,
            refTest.Percentage!.Value,
            submission.Language ?? "",
            refTest.SelectedAnswerIds,
            cancellationToken);

        return refTest;
    }
}
