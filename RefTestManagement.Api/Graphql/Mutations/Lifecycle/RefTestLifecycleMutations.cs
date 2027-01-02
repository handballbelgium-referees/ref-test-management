using System.Globalization;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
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
    /// <param name="sessionTokenService"></param>
    /// <param name="subscriptionService"></param>
    /// <param name="cancellationToken"></param>
    /// <param name="timeProvider">Server clock used for every start or resume decision.</param>
    /// <param name="noticeReceiptId">Receipt for a pending confirmation. A resume ignores it.</param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="RefTestExpiredException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Error<RefTestNotFoundException>]
    [Error<RefTestExpiredException>]
    [Error<InvalidRefTestStatusException>]
    [Error<RefTestValidationException>]
    [Error<PrivacyNoticeChangedException>]
    [Error<PrivacyNoticeUnavailableException>]
    public static async Task<ParticipantRefTestDto> StartRefTestAsync(
        string token,
        RefTestManagementContext context,
        [Service] RefTestExpirationConfiguration configuration,
        [Service] IRefTestSessionTokenService sessionTokenService,
        [Service] IRefTestSubscriptionService subscriptionService,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null,
        Guid? noticeReceiptId = null)
    {
        token = ParticipantInput.Token(token);

        var validity = configuration.ExpirationIfNotStarted;
        var (refTest, now, changed) = await ExamSessionLifecycle.StartAsync(context, token, sessionTokenService,
            noticeReceiptId, validity, timeProvider ?? TimeProvider.System, cancellationToken);

        if (refTest.Status == RefTestStatus.Expired)
        {
            await subscriptionService.PublishRefTestExpiredAsync(refTest.Id, refTest.Status, now, cancellationToken);
            throw new RefTestExpiredException();
        }

        // A resume, including one with no saved answers, never restarts the timer or publishes again.
        if (changed)
            await subscriptionService.PublishRefTestStartedAsync(
                refTest.Id, refTest.Status, refTest.StartedAt!.Value, cancellationToken);
        return await refTest.ToParticipantDtoAsync(now, validity, context, cancellationToken);
    }

    /// <summary>
    /// Exchanges an accepted participant invitation for a time-limited session credential.
    /// Reusing a pending credential cannot move its original expiration.
    /// </summary>
    /// <param name="token">The participant invitation or session credential.</param>
    /// <param name="context">The database context used to resolve the participant.</param>
    /// <param name="sessionTokenService">Creates the protected session credential.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <param name="timeProvider">The server clock for the active edition.</param>
    /// <returns>The participant session credential.</returns>
    [Error<RefTestNotFoundException>]
    [Error<RefTestValidationException>]
    [Error<PrivacyNoticeChangedException>]
    [Error<PrivacyNoticeUnavailableException>]
    public static async Task<ParticipantSessionDto> CreateRefTestSessionAsync(
        string token,
        RefTestManagementContext context,
        [Service] IRefTestSessionTokenService sessionTokenService,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null)
    {
        token = ParticipantInput.Token(token);

        var refTest = await context.RefTests.AsNoTracking()
            .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken)
            ?? throw new RefTestNotFoundException();
        refTest.EnsureParticipantAccess();

        if (refTest.Status is not (RefTestStatus.InProgress or RefTestStatus.Completed) &&
            !refTest.PrivacyNoticeAcceptedAt.HasValue)
            throw new RefTestValidationException(
                "The privacy notice must be accepted before creating a participant session.");

        if (refTest.Status == RefTestStatus.Pending)
            await PrivacyNoticeEvidenceStore.RequirePendingAsync(context, refTest, timeProvider ?? TimeProvider.System,
                cancellationToken);

        // A browser credential is never a renewal grant. The validator accounts for running timers.
        return new ParticipantSessionDto(RefTest.IsValidTokenFormat(token)
            ? sessionTokenService.Create(refTest)
            : token);
    }

    /// <summary>
    /// Records explicit acceptance of the currently published privacy notice.
    /// </summary>
    [Error<RefTestNotFoundException>]
    [Error<RefTestValidationException>]
    [Error<PrivacyNoticeChangedException>]
    [Error<PrivacyNoticeUnavailableException>]
    public static async Task<ParticipantRefTestDto> AcceptPrivacyNoticeAsync(
        string token,
        string noticeVersion,
        [Service] IPrivacyNoticeAcceptanceUnitOfWork unitOfWork,
        CancellationToken cancellationToken,
        [Service] TimeProvider timeProvider,
        [Service] RefTestExpirationConfiguration configuration,
        [Service] IDbContextFactory<RefTestManagementContext>? factory = null,
        string? noticeRevision = null,
        string? noticeLanguage = null,
        [ID<RefTestDto>] Guid? expectedAttemptId = null,
        string? noticeOfferRevision = null,
        bool acknowledgeOnly = false)
    {
        token = ParticipantInput.Token(token);
        PrivacyNoticeChoice? choice = null;
        if (expectedAttemptId.HasValue && noticeLanguage != null && noticeRevision != null && noticeOfferRevision != null)
        {
            _ = Guid.TryParseExact(noticeRevision, "D", out var edition);
            _ = long.TryParse(noticeOfferRevision, NumberStyles.None, CultureInfo.InvariantCulture, out var offered);
            choice = new PrivacyNoticeChoice(expectedAttemptId.Value, offered, edition, noticeVersion, noticeLanguage,
                acknowledgeOnly ? NoticePurpose.Acknowledgement : NoticePurpose.Confirmation);
        }

        var (refTest, receipt) = await new AcceptPrivacyNoticeHandler(unitOfWork, timeProvider)
            .HandleAsync(token, choice, cancellationToken);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (factory == null || refTest.Status != RefTestStatus.Completed || !refTest.ExamSessionEntryId.HasValue)
        {
            var projection = refTest.ToParticipantDto(now, configuration.ExpirationIfNotStarted);
            projection.NoticeReceiptId = receipt;
            return projection;
        }
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await refTest.ToParticipantDtoAsync(now, configuration.ExpirationIfNotStarted, db, cancellationToken);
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

        return await refTest.ToParticipantDtoAsync(now, configuration.ExpirationIfNotStarted, context, cancellationToken);
    }
    
    /// <summary>
    /// Complete a RefTest and record any immediate publication and owed delivery.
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
    /// <param name="factory">Creates a clean context after a concurrent session write.</param>
    /// <param name="resolver">Current operation for result timing.</param>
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
        [Service] RefTestExpirationConfiguration configuration,
        [Service] IDbContextFactory<RefTestManagementContext>? factory = null,
        HotChocolate.Resolvers.IResolverContext? resolver = null)
    {
        var token = ParticipantInput.Token(input.Token);
        var selectedAnswerIds = ParticipantInput.AnswerIds(input.SelectedAnswerIds);
        var language = ParticipantInput.Language(input.Language);

        var handler = new CompleteRefTestHandler(ihfRulesQuestionsService, subscriptionService, emailConfiguration,
            timeProvider, resolver?.Services.GetService<ISettingsReader>());
        CompletionSubmission? submission = null;
        for (var retry = 0; ; retry++)
        {
            await using var fresh = retry == 0 ? null : await factory!.CreateDbContextAsync(cancellationToken);
            var db = fresh ?? context;
            var refTest = await db.RefTests.FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken)
                ?? throw new RefTestNotFoundException();
            refTest.EnsureParticipantAccess();
            // The caller cannot select the source or bypass participant deadline checks.
            submission ??= new CompletionSubmission(refTest, selectedAnswerIds, language, RefTestCompletionSource.Participant);
            try
            {
                await handler.HandleAsync(refTest, submission,
                    new EfRefTestUnitOfWork(db, jobEnqueueService, timeProvider), cancellationToken);
                return await refTest.ToParticipantDtoAsync(timeProvider.GetUtcNow().UtcDateTime,
                    configuration.ExpirationIfNotStarted, db, cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex) when (retry < 2 && factory is not null &&
                !cancellationToken.IsCancellationRequested && ex.Entries is [{ Entity: ExamSession session }] &&
                session.Id == submission.SessionId)
            {
                // Another participant can advance this sitting while the question bank grades us.
                // Recheck the credential, membership, attempt version and timer in a fresh context.
            }
            catch (ScoringUnavailableException)
            {
                throw new GraphQLException(ErrorBuilder.New().SetCode("REFTEST_SCORING_UNAVAILABLE")
                    .SetMessage("The result could not be calculated. Please try again.").Build());
            }
        }
    }
}
