using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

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
    /// <param name="cancellationToken"></param>
    /// <param name="timeProvider">Server clock used for every start or resume decision.</param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="RefTestExpiredException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Error<RefTestNotFoundException>]
    [Error<RefTestExpiredException>]
    [Error<InvalidRefTestStatusException>]
    [Error<RefTestValidationException>]
    public static async Task<ParticipantRefTestDto> StartRefTestAsync(
        string token,
        RefTestManagementContext context,
        [Service] RefTestExpirationConfiguration configuration,
        [Service] PrivacyConfiguration privacyConfiguration,
        [Service] IRefTestSessionTokenService sessionTokenService,
        [Service] IRefTestSubscriptionService subscriptionService,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null)
    {
        token = ParticipantInput.Token(token);

        var validity = configuration.ExpirationIfNotStarted;
        var (refTest, now, changed) = await ExamSessionLifecycle.StartAsync(context, token, sessionTokenService,
            privacyConfiguration.NoticeVersion, validity, timeProvider ?? TimeProvider.System, cancellationToken);

        if (refTest.Status == RefTestStatus.Expired)
        {
            await subscriptionService.PublishRefTestExpiredAsync(refTest.Id, refTest.Status, now, cancellationToken);
            throw new RefTestExpiredException();
        }

        // A resume, including one with no saved answers, never restarts the timer or publishes again.
        if (changed)
            await subscriptionService.PublishRefTestStartedAsync(
                refTest.Id, refTest.Status, refTest.StartedAt!.Value, cancellationToken);
        return refTest.ToParticipantDto(now, validity);
    }

    /// <summary>
    /// Exchanges an accepted participant invitation for a time-limited session credential.
    /// Reusing a pending credential cannot move its original expiration.
    /// </summary>
    /// <param name="token">The participant invitation or session credential.</param>
    /// <param name="context">The database context used to resolve the participant.</param>
    /// <param name="sessionTokenService">Creates the protected session credential.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <returns>The participant session credential.</returns>
    [Error<RefTestNotFoundException>]
    [Error<RefTestValidationException>]
    public static async Task<ParticipantSessionDto> CreateRefTestSessionAsync(
        string token,
        RefTestManagementContext context,
        [Service] IRefTestSessionTokenService sessionTokenService,
        CancellationToken cancellationToken)
    {
        token = ParticipantInput.Token(token);

        var refTest = await context.RefTests.AsNoTracking()
            .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken)
            ?? throw new RefTestNotFoundException();
        refTest.EnsureParticipantAccess();

        if (!refTest.PrivacyNoticeAcceptedAt.HasValue)
            throw new RefTestValidationException(
                "The privacy notice must be accepted before creating a participant session.");

        return new ParticipantSessionDto(refTest.Status == RefTestStatus.Pending && !RefTest.IsValidTokenFormat(token)
            ? token
            : sessionTokenService.Create(refTest));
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
        [Service] TimeProvider timeProvider,
        [Service] RefTestExpirationConfiguration configuration)
    {
        if (noticeVersion != privacyConfiguration.NoticeVersion)
            throw new RefTestValidationException("The privacy notice has changed. Please review the current version.");

        token = ParticipantInput.Token(token);

        var refTest = await new AcceptPrivacyNoticeHandler(unitOfWork, timeProvider)
            .HandleAsync(token, noticeVersion, cancellationToken);

        return refTest.ToParticipantDto(timeProvider.GetUtcNow().UtcDateTime, configuration.ExpirationIfNotStarted);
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
    /// <param name="timeProvider">Server clock for the participant deadline.</param>
    /// <param name="configuration">Default validity for legacy attempts.</param>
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
        [Service] TimeProvider timeProvider,
        [Service] RefTestExpirationConfiguration configuration)
    {
        var token = ParticipantInput.Token(input.Token);
        var selectedAnswerIds = ParticipantInput.AnswerIds(input.SelectedAnswerIds);
        var language = ParticipantInput.Language(input.Language);

        var refTest = await context.RefTests
            .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken);

        if (refTest == null)
            throw new RefTestNotFoundException();

        refTest.EnsureParticipantAccess();
        if (refTest.Status != RefTestStatus.InProgress)
            throw new InvalidRefTestStatusException(refTest.Status, RefTestStatus.InProgress);

        var currentQuestionIndex = ParticipantInput.QuestionIndex(input.CurrentQuestionIndex, refTest);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        refTest.SaveProgress(currentQuestionIndex, selectedAnswerIds, language, now);
        await context.SaveChangesWithRetryAsync(cancellationToken);

        return refTest.ToParticipantDto(now, configuration.ExpirationIfNotStarted);
    }
    
    /// <summary>
    /// Complete a RefTest and (optional) send results email
    /// </summary>
    /// <param name="input"></param>
    /// <param name="context"></param>
    /// <param name="ihfRulesQuestionsService"></param>
    /// <param name="jobEnqueueService"></param>
    /// <param name="emailConfiguration"></param>
    /// <param name="subscriptionService"></param>
    /// <param name="sessionTokenService">Validates participant session credentials.</param>
    /// <param name="cancellationToken"></param>
    /// <param name="timeProvider">Server clock for the participant deadline.</param>
    /// <param name="configuration">Default validity for legacy attempts.</param>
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
        [Service] IRefTestSubscriptionService subscriptionService,
        [Service] IRefTestSessionTokenService sessionTokenService,
        CancellationToken cancellationToken,
        [Service] TimeProvider timeProvider,
        [Service] RefTestExpirationConfiguration configuration)
    {
        var token = ParticipantInput.Token(input.Token);
        var selectedAnswerIds = ParticipantInput.AnswerIds(input.SelectedAnswerIds);
        var language = ParticipantInput.Language(input.Language);

        var refTest = await context.RefTests
            .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken)
            ?? throw new RefTestNotFoundException();

        refTest.EnsureParticipantAccess();
        // The completion source is fixed here: whether the time limit is enforced is not something
        // a caller of the API may choose.
        try
        {
            await new CompleteRefTestHandler(
                    ihfRulesQuestionsService, subscriptionService, emailConfiguration,
                    timeProvider)
                .HandleAsync(refTest, selectedAnswerIds, language, RefTestCompletionSource.Participant,
                    new EfRefTestUnitOfWork(context, jobEnqueueService), cancellationToken);
        }
        catch (ScoringUnavailableException)
        {
            throw new GraphQLException(ErrorBuilder.New().SetCode("REFTEST_SCORING_UNAVAILABLE")
                .SetMessage("The result could not be calculated. Please try again.").Build());
        }
        return refTest.ToParticipantDto(timeProvider.GetUtcNow().UtcDateTime, configuration.ExpirationIfNotStarted);
    }
}
