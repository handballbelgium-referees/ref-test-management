using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using Microsoft.EntityFrameworkCore;
using IAuthorizationService = Microsoft.AspNetCore.Authorization.IAuthorizationService;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;

/// <summary>
/// RefTest update mutations
/// </summary>
[MutationType]
public static partial class RefTestUpdateMutations
{
    /// <summary>
    /// Update RefTest participant details (firstName, lastName, email)
    /// </summary>
    /// <param name="input"></param>
    /// <param name="corrections">Isolated owner of the correction, delivery and privacy transaction.</param>
    /// <param name="cancellationToken"></param>
    /// <param name="httpContextAccessor">Current staff principal.</param>
    /// <param name="authorization">Live send permission when inviting the new address.</param>
    /// <param name="features">Live delivery controls for an explicit resend.</param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Authorize(Policy = "live:" + Permissions.RefTests.UpdateDetails)]
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    public static async Task<RefTestDto> UpdateRefTestDetailsAsync(
        UpdateRefTestDetailsInput input,
        [Service] IRecipientCorrectionUnitOfWork corrections,
        CancellationToken cancellationToken,
        [Service] IHttpContextAccessor? httpContextAccessor = null,
        [Service] IAuthorizationService? authorization = null,
        [Service] FeatureAccess? features = null)
    {
        var command = new RecipientCorrection(input.Id, input.FirstName, input.LastName, input.Email,
            input.ExpectedVersion, input.ConfirmSameParticipant, input.ResendInvitation);
        try
        {
            var result = await RefTestUpdateHandler.UpdateDetailsAsync(command, corrections, cancellationToken,
                () => CanSendAsync(httpContextAccessor, authorization), features);
            return result.ToDto();
        }
        catch (Exception ex) when (ex is RecipientCorrectionException or RefTestExpiredException
            or UnauthorizedAccessException or SettingsValidationException or RefTestValidationException)
        {
            // A provider receipt needing review is a successful correction. A privacy conflict
            // is a rejected operation and must never identify the mailbox or pending request.
            var failure = ex is RefTestValidationException
                ? new RecipientCorrectionException(RecipientCorrectionException.Unavailable) : ex;
            throw new GraphQLException(ErrorBuilder.New().SetCode(MutationErrorHandling.GetErrorCode(failure))
                .SetMessage(MutationErrorHandling.GetUserSafeMessage(failure)).Build());
        }
        catch (Exception ex) when (ex is not (RefTestNotFoundException or InvalidRefTestStatusException)
            && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // A provider exception may contain private values, and an interrupted acknowledgement
            // does not establish whether the correction committed. Never encourage an automatic replay.
            throw new GraphQLException(ErrorBuilder.New().SetCode("REFTEST_OUTCOME_UNKNOWN")
                .SetMessage("Refresh the RefTest and check its current details before trying again.").Build());
        }
    }

    /// <summary>
    /// Update RefTest configuration (titleId, numberOfQuestions, maxTimeInMinutes, questionIds)
    /// </summary>
    /// <param name="input"></param>
    /// <param name="context"></param>
    /// <param name="ihfRulesQuestionsService"></param>
    /// <param name="jobEnqueueService">Stages work in the update transaction.</param>
    /// <param name="cancellationToken"></param>
    /// <param name="features">Configuration and question selection controls.</param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Authorize(Policy = "live:" + Permissions.RefTests.UpdateConfiguration)]
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    public static async Task<RefTestDto> UpdateRefTestConfigurationAsync(
        UpdateRefTestConfigurationInput input,
        RefTestManagementContext context,
        [Service] IIhfRulesQuestionsService ihfRulesQuestionsService,
        [Service] IJobEnqueueService jobEnqueueService,
        CancellationToken cancellationToken,
        [Service] FeatureAccess? features = null)
    {
        List<SettingId> required = [SettingId.FeatureChangeConfiguration];
        if (input.SpecificQuestionNumbers is not null) required.Add(SettingId.FeatureChooseQuestions);
        if (input.RandomQuestions) required.Add(SettingId.FeatureRedrawQuestions);
        await MutationErrorHandling.RequireFeaturesAsync(features, 1, cancellationToken, [.. required]);

        // Title resolution is shared with creation and may stage a new title in this context, so it
        // runs here, before the use case saves.
        var titleId = input.Title.Id
                      ?? (input.Title.Name is not null
                          ? (await RefTestTitleResolution.ResolveOrCreateAsync(context, input.Title.Name, cancellationToken)).Id
                          : throw new ArgumentException("Either Title.Id or Title.Name must be provided."));

        var refTest = await RefTestUpdateHandler.UpdateConfigurationAsync(
            input.Id, titleId, input.NumberOfQuestions, input.MaxTimeInMinutes,
            input.SpecificQuestionNumbers, input.RandomQuestions, ihfRulesQuestionsService,
            new EfRefTestUnitOfWork(context, jobEnqueueService), cancellationToken);

        await context.Entry(refTest).Reference(r => r.Title).LoadAsync(cancellationToken);
        return refTest.ToDto();
    }

    /// <summary>
    /// Extend time for an in-progress RefTest
    /// </summary>
    /// <param name="input"></param>
    /// <param name="context"></param>
    /// <param name="subscriptionService"></param>
    /// <param name="jobEnqueueService">Stages work in the update transaction.</param>
    /// <param name="cancellationToken"></param>
    /// <param name="timeProvider">Clock for the extension event.</param>
    /// <param name="features">Availability of new extensions.</param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Authorize(Policy = "live:" + Permissions.RefTests.ExtendTime)]
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    public static async Task<RefTestDto> ExtendRefTestTimeAsync(
        ExtendRefTestTimeInput input,
        RefTestManagementContext context,
        [Service] IRefTestSubscriptionService subscriptionService,
        [Service] IJobEnqueueService jobEnqueueService,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null,
        [Service] FeatureAccess? features = null)
    {
        await MutationErrorHandling.RequireFeaturesAsync(features, 1, cancellationToken, SettingId.FeatureGrantExtraTime);
        var refTest = await RefTestUpdateHandler.ExtendTimeAsync(
            input.Id, input.AdditionalMinutes, subscriptionService, timeProvider ?? TimeProvider.System,
            new EfRefTestUnitOfWork(context, jobEnqueueService), cancellationToken);
        return refTest.ToDto();
    }

    /// <summary>
    /// Update RefTest notification settings
    /// </summary>
    /// <param name="input"></param>
    /// <param name="context"></param>
    /// <param name="jobEnqueueService"></param>
    /// <param name="cancellationToken"></param>
    /// <param name="timeProvider">Server clock used before changing invitation delivery.</param>
    /// <param name="expiration">Validity for legacy attempts.</param>
    /// <param name="httpContextAccessor">Current staff principal.</param>
    /// <param name="authorization">Live send permission when staging an invitation.</param>
    /// <param name="features">Controls for new automatic mail enrollment.</param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    [Authorize(Policy = "live:" + Permissions.RefTests.UpdateNotifications)]
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    public static Task<RefTestDto> UpdateRefTestNotificationSettingsAsync(
        UpdateRefTestNotificationSettingsInput input,
        RefTestManagementContext context,
        [Service] IJobEnqueueService jobEnqueueService,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null,
        [Service] RefTestExpirationConfiguration? expiration = null,
        [Service] IHttpContextAccessor? httpContextAccessor = null,
        [Service] IAuthorizationService? authorization = null,
        [Service] FeatureAccess? features = null) =>
        UpdateAsync(context, jobEnqueueService, timeProvider, expiration, httpContextAccessor, authorization,
            (work, policy) => RefTestUpdateHandler.UpdateNotificationSettingsAsync(
                input.Id, input.SendInvitationsAutomatically, input.SendResultsAutomatically,
                work, cancellationToken, policy, features));

    /// <summary>
    /// Regenerate a pending RefTest's link before the start deadline, preserving any planned delivery.
    /// </summary>
    /// <param name="refTestId"></param>
    /// <param name="context"></param>
    /// <param name="jobEnqueueService"></param>
    /// <param name="cancellationToken"></param>
    /// <param name="timeProvider">Server clock used before rotating a link.</param>
    /// <param name="expiration">Validity for legacy attempts.</param>
    /// <param name="httpContextAccessor">Current staff principal.</param>
    /// <param name="authorization">Live send permission when replacing a queued or delivered invitation.</param>
    /// <param name="features">Optional rotation and delivery controls.</param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Authorize(Policy = "live:" + Permissions.RefTests.RegenerateToken)]
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    public static Task<RefTestDto> RegenerateRefTestTokenAsync(
        [ID<RefTestDto>] Guid refTestId,
        RefTestManagementContext context,
        [Service] IJobEnqueueService jobEnqueueService,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null,
        [Service] RefTestExpirationConfiguration? expiration = null,
        [Service] IHttpContextAccessor? httpContextAccessor = null,
        [Service] IAuthorizationService? authorization = null,
        [Service] FeatureAccess? features = null) =>
        UpdateAsync(context, jobEnqueueService, timeProvider, expiration, httpContextAccessor, authorization,
            (work, policy) => RefTestUpdateHandler.RegenerateTokenAsync(refTestId, work, cancellationToken, policy, features));

    private static async Task<bool> CanSendAsync(IHttpContextAccessor? accessor, IAuthorizationService? authorization)
    {
        var user = accessor?.HttpContext?.User;
        if (authorization is null || user?.Identity?.IsAuthenticated != true)
            return false;
        var policy = TaskAuthorizationPolicyProvider.Live(Permissions.RefTests.SendInvitations);
        return (await authorization.AuthorizeAsync(user, null, policy)).Succeeded;
    }

    private static async Task<RefTestDto> UpdateAsync(
        RefTestManagementContext context, IJobEnqueueService jobs, TimeProvider? timeProvider,
        RefTestExpirationConfiguration? expiration, IHttpContextAccessor? accessor, IAuthorizationService? authorization,
        Func<EfRefTestUnitOfWork, InvitationUpdatePolicy, Task<RefTest>> change)
    {
        // The operation has its own live policy. Only a change that also sends an invitation
        // needs the additional send grant, checked against both current claims and the provider.
        var work = new EfRefTestUnitOfWork(context, jobs);
        var invitation = new InvitationUpdatePolicy(timeProvider ?? TimeProvider.System,
            (expiration ?? new RefTestExpirationConfiguration()).ExpirationIfNotStarted,
            () => CanSendAsync(accessor, authorization), work.GetPendingInvitationIntentAsync);
        try
        {
            return (await change(work, invitation)).ToDto();
        }
        catch (Exception ex) when (ex is RefTestExpiredException or RefTestScheduleConflictException
            or DbUpdateConcurrencyException or UnauthorizedAccessException or SettingsValidationException)
        {
            throw new GraphQLException(ErrorBuilder.New().SetCode(MutationErrorHandling.GetErrorCode(ex))
                .SetMessage(MutationErrorHandling.GetUserSafeMessage(ex)).Build());
        }
    }
}
