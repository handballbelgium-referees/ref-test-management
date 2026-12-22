using Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;

/// <summary>
/// RefTest lifecycle mutations (start, save progress, complete)
/// </summary>
[MutationType]
public static partial class RefTestLifecycleMutations
{
    /// <summary>
    /// Start a RefTest
    /// </summary>
    /// <param name="token"></param>
    /// <param name="context"></param>
    /// <param name="configuration"></param>
    /// <param name="privacyConfiguration"></param>
    /// <param name="sessionTokenService"></param>
    /// <param name="subscriptionService"></param>
    /// <param name="questionsService">Resolves the assignment before the clock starts.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="RefTestExpiredException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Error<RefTestNotFoundException>]
    [Error<RefTestExpiredException>]
    [Error<InvalidRefTestStatusException>]
    [Error<RefTestValidationException>]
    [Error<RulesQuestionsUnavailableException>]
    public static async Task<ParticipantRefTestDto> StartRefTestAsync(
        string token,
        RefTestManagementContext context,
        [Service] RefTestExpirationConfiguration configuration,
        [Service] PrivacyConfiguration privacyConfiguration,
        [Service] IRefTestSessionTokenService sessionTokenService,
        [Service] IRefTestSubscriptionService subscriptionService,
        [Service] IIhfRulesQuestionsService questionsService,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null)
    {
        token = ParticipantInput.Token(token);

        var refTest = await context.RefTests
            .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken);

        if (refTest == null)
            throw new RefTestNotFoundException();

        var clock = timeProvider ?? TimeProvider.System;
        var now = clock.GetUtcNow().UtcDateTime;
        if (refTest.PendingSubmissionId.HasValue)
            throw new InvalidRefTestStatusException("Final answers have already been submitted.");
        var resume = refTest.Status == RefTestStatus.InProgress;
        if (refTest.IsExpired(configuration.ExpirationIfNotStarted, now))
        {
            if (resume) throw new RefTestExpiredException();
            refTest.Expire(now);
            await context.SaveChangesWithRetryAsync(cancellationToken);
            
            // Publish subscription event
            await subscriptionService.PublishRefTestExpiredAsync(
                refTest.Id,
                refTest.Status,
                now,
                cancellationToken);
            
            throw new RefTestExpiredException();
        }

        if (!resume)
            refTest.EnsureCanStart(privacyConfiguration.NoticeVersion, now);
        else if (refTest.IsAnonymized || !refTest.PrivacyNoticeAcceptedAt.HasValue ||
                 refTest.PrivacyNoticeVersion != privacyConfiguration.NoticeVersion)
            throw new RefTestValidationException("The current privacy notice must be accepted before resuming.");

        var version = refTest.Version;
        List<Question> questions;
        try
        {
            RefTest.ValidateQuestions(refTest.NumberOfQuestions, refTest.QuestionIds);
            questions = await QuestionSetValidator.LoadAsync(questionsService, refTest.QuestionIds,
                includeNumber: false, includeIsCorrect: false, cancellationToken);
            QuestionSetValidator.ValidateSelections(questions, refTest.SelectedAnswerIds);
        }
        catch (Exception ex) when (ex is RefTestValidationException or TimeoutException ||
                                   (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new RulesQuestionsUnavailableException("The full assessment is temporarily unavailable.", ex);
        }

        // Do not let a reset, withdrawal or replacement during bank I/O start a different attempt.
        await context.Entry(refTest).ReloadAsync(cancellationToken);
        if (context.Entry(refTest).State == Microsoft.EntityFrameworkCore.EntityState.Detached ||
            refTest.Version != version)
            throw new InvalidRefTestStatusException("The assessment changed. Please reopen it.");

        now = clock.GetUtcNow().UtcDateTime;
        if (refTest.IsExpired(configuration.ExpirationIfNotStarted, now))
            throw new RefTestExpiredException();
        if (resume) return refTest.ToParticipantDto(now, questions);

        refTest.Start(privacyConfiguration.NoticeVersion, now);
        await context.SaveChangesWithRetryAsync(cancellationToken);
        
        // Publish subscription event
        await subscriptionService.PublishRefTestStartedAsync(
            refTest.Id,
            refTest.Status,
            refTest.StartedAt!.Value,
            cancellationToken);

        return refTest.ToParticipantDto(clock.GetUtcNow().UtcDateTime, questions);
    }

    /// <summary>
    /// Exchanges an accepted participant invitation or session credential for a fresh,
    /// time-limited session credential.
    /// </summary>
    /// <param name="token">The participant invitation or session credential.</param>
    /// <param name="context">The database context used to resolve the participant.</param>
    /// <param name="privacyConfiguration">The current notice required for this session.</param>
    /// <param name="sessionTokenService">Creates the protected session credential.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <returns>The new participant session credential.</returns>
    [Error<RefTestNotFoundException>]
    [Error<RefTestValidationException>]
    public static async Task<ParticipantSessionDto> CreateRefTestSessionAsync(
        string token,
        RefTestManagementContext context,
        [Service] IRefTestSessionTokenService sessionTokenService,
        [Service] PrivacyConfiguration privacyConfiguration,
        CancellationToken cancellationToken)
    {
        token = ParticipantInput.Token(token);

        var refTest = await context.RefTests
            .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken);

        if (refTest is null || refTest.IsAnonymized)
            throw new RefTestNotFoundException();

        if (!refTest.PrivacyNoticeAcceptedAt.HasValue || refTest.PrivacyNoticeVersion != privacyConfiguration.NoticeVersion)
            throw new RefTestValidationException(
                "The privacy notice must be accepted before creating a participant session.");

        return new ParticipantSessionDto(sessionTokenService.Create(refTest));
    }

    /// <summary>
    /// Records explicit acceptance of the currently published privacy notice.
    /// </summary>
    [Error<RefTestNotFoundException>]
    [Error<RefTestValidationException>]
    public static async Task<ParticipantRefTestDto> AcceptPrivacyNoticeAsync(
        string token,
        string noticeVersion,
        [Service] PrivacyConfiguration privacyConfiguration,
        [Service] IPrivacyNoticeAcceptanceUnitOfWork unitOfWork,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null)
    {
        if (noticeVersion != privacyConfiguration.NoticeVersion)
            throw new RefTestValidationException("The privacy notice has changed. Please review the current version.");

        token = ParticipantInput.Token(token);

        var refTest = await new AcceptPrivacyNoticeHandler(
                unitOfWork,
                timeProvider ?? TimeProvider.System)
            .HandleAsync(token, noticeVersion, cancellationToken);

        return refTest.ToParticipantDto();
    }

    /// <summary>
    /// Queues a durable one-RefTest withdrawal for the holder of its invitation or session token. The
    /// background worker performs the anonymization and publishes the update after it commits.
    /// </summary>
    [Error<RefTestNotFoundException>]
    [Error<RefTestValidationException>]
    public static async Task<bool> WithdrawConsentAsync(
        string token,
        [Service] IPrivacyWithdrawalRequestService withdrawalRequestService,
        CancellationToken cancellationToken)
    {
        token = ParticipantInput.Token(token);

        if (!await withdrawalRequestService.RequestForParticipantAsync(token, cancellationToken))
            throw new RefTestNotFoundException();

        return true;
    }

    /// <summary>
    /// Save RefTest progress (current question and selected answers)
    /// </summary>
    /// <param name="input"></param>
    /// <param name="context"></param>
    /// <param name="sessionTokenService">Validates participant session credentials.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    [Error<RefTestValidationException>]
    public static async Task<ParticipantRefTestDto> SaveRefTestProgressAsync(
        SaveRefTestProgressInput input,
        RefTestManagementContext context,
        [Service] IRefTestSessionTokenService sessionTokenService,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null)
    {
        var token = ParticipantInput.Token(input.Token);
        var selectedAnswerIds = ParticipantInput.AnswerIds(input.SelectedAnswerIds);
        var language = ParticipantInput.Language(input.Language);

        var refTest = await context.RefTests
            .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken);

        if (refTest == null)
            throw new RefTestNotFoundException();

        if (refTest.Status != RefTestStatus.InProgress)
            throw new InvalidRefTestStatusException(refTest.Status, RefTestStatus.InProgress);

        if (!string.Equals(input.ExpectedRevision, refTest.ProgressRevision(), StringComparison.Ordinal))
            throw new RefTestValidationException("Progress changed. Refresh before saving again.");

        var currentQuestionIndex = ParticipantInput.QuestionIndex(input.CurrentQuestionIndex, refTest);

        refTest.SaveProgress(currentQuestionIndex, selectedAnswerIds, language, timeProvider?.GetUtcNow().UtcDateTime);
        await context.SaveChangesWithRetryAsync(cancellationToken);

        return refTest.ToParticipantDto();
    }
    
    /// <summary>
    /// Complete a RefTest and (optional) send results email
    /// </summary>
    /// <param name="input"></param>
    /// <param name="context"></param>
    /// <param name="ihfRulesQuestionsService"></param>
    /// <param name="jobEnqueueService"></param>
    /// <param name="emailConfiguration"></param>
    /// <param name="scoreConfiguration">Rules sent to the question bank.</param>
    /// <param name="subscriptionService"></param>
    /// <param name="sessionTokenService">Validates participant session credentials.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    [Error<RefTestValidationException>]
    public static async Task<ParticipantRefTestDto> CompleteRefTestAsync(
        CompleteRefTestInput input,
        RefTestManagementContext context,
        [Service] IIhfRulesQuestionsService ihfRulesQuestionsService,
        [Service] IJobEnqueueService jobEnqueueService,
        [Service] EmailConfiguration emailConfiguration,
        [Service] ScoreConfiguration scoreConfiguration,
        [Service] IRefTestSubscriptionService subscriptionService,
        [Service] IRefTestSessionTokenService sessionTokenService,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null,
        [Service] BackgroundJobConfiguration? jobs = null,
        [Service] PrivacyConfiguration? privacy = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var token = ParticipantInput.Token(input.Token);
        var selectedAnswerIds = ParticipantInput.AnswerIds(input.SelectedAnswerIds);
        var language = ParticipantInput.Language(input.Language);
        var refTest = await context.RefTests
            .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken)
            ?? throw new RefTestNotFoundException();

        ParticipantRefTestDto Replay(RefTest current)
        {
            if (current.IsAnonymized || current.Language != language ||
                current.SelectedAnswerIds.Count != selectedAnswerIds.Count ||
                !current.SelectedAnswerIds.ToHashSet(StringComparer.Ordinal).SetEquals(selectedAnswerIds))
                throw new RefTestValidationException("The saved answers differ from this submission.");
            if (current.Status == RefTestStatus.Completed) return current.ToParticipantDto();
            // Older clients treat every non-null completion payload as a scored result.
            throw new InvalidRefTestStatusException("Submission in progress. Check the assessment for results.");
        }

        if (refTest.PendingSubmissionId.HasValue || refTest.Status == RefTestStatus.Completed)
            return Replay(refTest);
        refTest.EnsureCanComplete(RefTestCompletionSource.Participant, clock.GetUtcNow().UtcDateTime);
        if (refTest.PrivacyNoticeVersion != (privacy ?? new PrivacyConfiguration()).NoticeVersion ||
            refTest.PrivacyNoticeAcceptedAt == null)
            throw new RefTestValidationException("The current privacy notice must be accepted before submission.");
        RefTest.ValidateQuestions(refTest.NumberOfQuestions, refTest.QuestionIds);
        var questions = await QuestionSetValidator.LoadAsync(ihfRulesQuestionsService, refTest.QuestionIds,
            includeNumber: false, includeIsCorrect: true, cancellationToken);
        QuestionSetValidator.ValidateSelections(questions, selectedAnswerIds);
        if (!RefTest.IsValidTokenFormat(token) &&
            (!sessionTokenService.TryUnprotect(token, out var claims) || claims == null ||
             !sessionTokenService.IsValidFor(claims, refTest)))
            throw new RefTestNotFoundException();

        Domain.Jobs.Job claim;
        try
        {
            claim = await SubmissionStore.ReserveAsync(context, refTest, selectedAnswerIds, language, clock,
                TimeSpan.FromMinutes((jobs ?? new BackgroundJobConfiguration()).LockDurationMinutes), cancellationToken);
        }
        catch (DbUpdateException)
        {
            context.ChangeTracker.Clear();
            var winner = await context.RefTests.AsNoTracking()
                .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken);
            if (winner == null) throw new RefTestNotFoundException();
            if (winner.PendingSubmissionId.HasValue || winner.Status == RefTestStatus.Completed)
                return Replay(winner);
            throw;
        }

        // If this request is interrupted the worker can recover only this frozen selection.
        using var trace = ScoringDiagnostics.StartClaim(claim, "api");
        var ownership = new ExpirationCommit(context, claim, clock, jobs);
        try
        {
            await new CompleteRefTestHandler(ihfRulesQuestionsService, subscriptionService, emailConfiguration,
                    clock, scoreConfiguration)
                .HandleAsync(refTest, refTest.SelectedAnswerIds, refTest.Language, RefTestCompletionSource.ExpirationService,
                    new EfRefTestUnitOfWork(context, jobEnqueueService), cancellationToken,
                    ct => ownership.VerifyScoreAsync(refTest.Id, refTest.Version, true, ct), ownership.SaveScoreAsync, questions);
        }
        catch (ScoringRedirectException error)
        {
            await ownership.FailRedirectAsync(error, cancellationToken);
            throw new InvalidRefTestStatusException("Submission saved. Check the assessment for results.");
        }
        ScoringDiagnostics.Record("published");
        return refTest.ToParticipantDto();
    }
}
