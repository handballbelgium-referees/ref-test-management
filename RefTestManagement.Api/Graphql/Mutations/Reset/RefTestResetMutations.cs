using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using IAuthorizationService = Microsoft.AspNetCore.Authorization.IAuthorizationService;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Reset;

/// <summary>
/// RefTest reset mutations
/// </summary>
[MutationType]
public static partial class RefTestResetMutations
{
    /// <summary>
    /// Reset one or more RefTests to allow retake. Both reset modes preserve known scoring rules and audit history.
    /// </summary>
    /// <param name="input">The input containing the IDs of the RefTests to reset and the reset type.</param>
    /// <param name="context">The database context for accessing RefTests and related entities.</param>
    /// <param name="jobEnqueueService">Service for enqueuing and canceling job notifications.</param>
    /// <param name="subscriptionService">Service for managing RefTest subscriptions.</param>
    /// <param name="httpContextAccessor">The HTTP context accessor for accessing the current HTTP context.</param>
    /// <param name="loggerFactory">The logger factory for creating loggers.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <param name="timeProvider">Server clock used to check the start deadline.</param>
    /// <param name="expiration">Legacy validity for attempts without a stored cutoff.</param>
    /// <param name="authorization">Additional live permission check when replacing a closed window.</param>
    /// <param name="features">Current restrictions and effective scoring defaults for legacy standalone attempts.</param>
    /// <returns></returns>
    [Authorize(Policy = "live:" + Permissions.RefTests.Reset)]
    public static async Task<ResetRefTestsResult> ResetRefTestsAsync(
        ResetRefTestsInput input,
        RefTestManagementContext context,
        [Service] IJobEnqueueService jobEnqueueService,
        [Service] IRefTestSubscriptionService subscriptionService,
        [Service] IHttpContextAccessor httpContextAccessor,
        [Service] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null,
        [Service] RefTestExpirationConfiguration? expiration = null,
        [Service] IAuthorizationService? authorization = null,
        [Service] FeatureAccess? features = null)
    {
        var logger = loggerFactory.CreateLogger(nameof(RefTestResetMutations));
        var correlationId = MutationErrorHandling.GetCorrelationId(httpContextAccessor);
        var result = new ResetRefTestsResult
        {
            TotalRequested = input.Ids.Count,
            ResetRefTests = [],
            Errors = []
        };

        var canReschedule = input.ReplacementSchedule is not null &&
            await CanRescheduleAsync(httpContextAccessor, authorization);
        if (input.ReplacementSchedule is not null && !canReschedule)
            return result with
            {
                Failed = input.Ids.Count,
                Errors = [.. input.Ids.Select(id => new ResetRefTestsError { RefTestId = id,
                    ErrorCode = "REFTEST_FORBIDDEN", ErrorMessage = "You do not have permission for this action." })]
            };
        var current = await MutationErrorHandling.RequireFeaturesAsync(features, input.Ids.Count, cancellationToken,
            input.ResetType == RefTestResetType.Hard ? SettingId.FeatureHardReset : SettingId.FeatureSoftReset);
        var unitOfWork = new EfRefTestUnitOfWork(context, jobEnqueueService);
        // Only the existing policy-adoption path uses these values. Known rules stay frozen.
        var outcome = await CheckedAsync(new ResetRefTestsHandler(subscriptionService, timeProvider ?? TimeProvider.System,
                current.Values.Features, expiration, current.Values.ToScoreConfiguration())
            .HandleAsync(input.Ids, input.ResetType, input.RegenerateToken, unitOfWork, cancellationToken,
                input.ReplacementSchedule?.ToRequest(), input.ExpectedVersion, canReschedule,
                unitOfWork.GetPendingInvitationIntentAsync, unitOfWork.GetSessionScoringPolicyAsync,
                input.ReopeningFingerprint, input.AcknowledgeReopening));

        var errors = new List<ResetRefTestsError>();
        foreach (var failure in outcome.Failures)
        {
            var warning = failure.Exception as SessionReopeningRequiredException;
            errors.Add(new ResetRefTestsError
            {
                RefTestId = failure.RefTestId,
                ErrorCode = failure.AlreadyPublished ? "REFTEST_ALREADY_PUBLISHED" :
                    warning?.ErrorCode ?? MutationErrorHandling.GetErrorCode(failure.Exception),
                ErrorMessage = failure.AlreadyPublished ? "The result was published. Create a new RefTest instead." :
                    warning?.Message ?? MutationErrorHandling.GetUserSafeMessage(failure.Exception),
                ReopeningFingerprint = warning?.Fingerprint,
                AnswerKeyExposed = warning?.AnswerKeyExposed ?? false
            });
            if (warning != null || failure.AlreadyPublished)
                continue;
            MutationErrorHandling.LogMutationFailure(
                logger, failure.Exception, nameof(ResetRefTestsAsync), correlationId, failure.RefTestId);
        }

        result.ResetRefTests.AddRange(outcome.Reset.Select(item => item.RefTest.ToDto()));
        return result with
        {
            SuccessfullyReset = outcome.Reset.Count,
            Failed = input.Ids.Count - outcome.Reset.Count,
            Errors = errors
        };
    }
    /// <summary>
    /// Revive expired RefTests with a new token. A closed schedule requires a single attempt and a replacement window.
    /// </summary>
    /// <param name="ids">The IDs of the RefTests to revive.</param>
    /// <param name="context">The database context for accessing RefTests and related entities.</param>
    /// <param name="jobEnqueueService">Service for enqueuing and canceling job notifications.</param>
    /// <param name="subscriptionService">Service for managing RefTest subscriptions.</param>
    /// <param name="httpContextAccessor">The HTTP context accessor for accessing the current HTTP context.</param>
    /// <param name="loggerFactory">The logger factory for creating loggers.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <param name="timeProvider">Server clock used to check the start deadline.</param>
    /// <param name="expiration">Legacy validity for attempts without a stored cutoff.</param>
    /// <param name="authorization">Additional live permission check when replacing a closed window.</param>
    /// <param name="replacementSchedule">The proposed replacement for a closed schedule.</param>
    /// <param name="expectedVersion">The version of the single attempt whose schedule is changing.</param>
    /// <param name="reopeningFingerprint">Server review of the proposed reopening, scoped to this attempt.</param>
    /// <param name="acknowledgeReopening">Confirm the disclosure warning for the reviewed sitting.</param>
    /// <param name="features">Reads the current restrictions before changing a credential.</param>
    /// <returns></returns>
    [Authorize(Policy = "live:" + Permissions.RefTests.Revive)]
    public static async Task<ReviveRefTestsResult> ReviveRefTestsAsync(
        [ID<RefTestDto>] List<Guid> ids,
        RefTestManagementContext context,
        [Service] IJobEnqueueService jobEnqueueService,
        [Service] IRefTestSubscriptionService subscriptionService,
        [Service] IHttpContextAccessor httpContextAccessor,
        [Service] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null,
        [Service] RefTestExpirationConfiguration? expiration = null,
        [Service] IAuthorizationService? authorization = null,
        RefTestScheduleInput? replacementSchedule = null,
        long? expectedVersion = null,
        string? reopeningFingerprint = null,
        bool acknowledgeReopening = false,
        [Service] FeatureAccess? features = null)
    {
        var logger = loggerFactory.CreateLogger(nameof(RefTestResetMutations));
        var correlationId = MutationErrorHandling.GetCorrelationId(httpContextAccessor);
        var result = new ReviveRefTestsResult
        {
            TotalRequested = ids.Count,
            RevivedRefTests = [],
            Errors = []
        };

        var canReschedule = replacementSchedule is not null &&
            await CanRescheduleAsync(httpContextAccessor, authorization);
        if (replacementSchedule is not null && !canReschedule)
            return result with
            {
                Failed = ids.Count,
                Errors = [.. ids.Select(id => new ReviveRefTestsError { RefTestId = id,
                    ErrorCode = "REFTEST_FORBIDDEN", ErrorMessage = "You do not have permission for this action." })]
            };
        var current = await MutationErrorHandling.RequireFeaturesAsync(features, ids.Count, cancellationToken,
            SettingId.FeatureRevive);
        var unitOfWork = new EfRefTestUnitOfWork(context, jobEnqueueService);
        var outcome = await CheckedAsync(new ReviveRefTestsHandler(subscriptionService, timeProvider ?? TimeProvider.System,
                current.Values.Features, expiration)
            .HandleAsync(ids, unitOfWork, cancellationToken, replacementSchedule?.ToRequest(), expectedVersion,
                canReschedule, unitOfWork.GetPendingInvitationIntentAsync, reopeningFingerprint, acknowledgeReopening));

        var errors = new List<ReviveRefTestsError>();
        foreach (var failure in outcome.Failures)
        {
            var warning = failure.Exception as SessionReopeningRequiredException;
            errors.Add(new ReviveRefTestsError
            {
                RefTestId = failure.RefTestId,
                ErrorCode = warning?.ErrorCode ?? MutationErrorHandling.GetErrorCode(failure.Exception),
                ErrorMessage = warning?.Message ?? MutationErrorHandling.GetUserSafeMessage(failure.Exception),
                ReopeningFingerprint = warning?.Fingerprint,
                AnswerKeyExposed = warning?.AnswerKeyExposed ?? false
            });
            if (warning != null)
                continue;
            MutationErrorHandling.LogMutationFailure(
                logger, failure.Exception, nameof(ReviveRefTestsAsync), correlationId, failure.RefTestId);
        }

        result.RevivedRefTests.AddRange(outcome.Revived.Select(refTest => refTest.ToDto()));
        return result with
        {
            SuccessfullyRevived = outcome.Revived.Count,
            Failed = outcome.Failures.Count,
            Errors = errors
        };
    }

    private static async Task<T> CheckedAsync<T>(Task<T> operation)
    {
        try
        {
            return await operation;
        }
        catch (SettingsValidationException ex)
        {
            throw new GraphQLException(ErrorBuilder.New().SetCode(MutationErrorHandling.GetErrorCode(ex))
                .SetMessage(MutationErrorHandling.GetUserSafeMessage(ex)).Build());
        }
    }

    private static async Task<bool> CanRescheduleAsync(IHttpContextAccessor accessor, IAuthorizationService? authorization)
    {
        var user = accessor.HttpContext?.User;
        if (authorization is null || user?.Identity?.IsAuthenticated != true)
            return false;

        var policy = TaskAuthorizationPolicyProvider.Live(Permissions.RefTests.Reschedule);
        return (await authorization.AuthorizeAsync(user, null, policy)).Succeeded;
    }
}
