using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using Microsoft.EntityFrameworkCore;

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
    /// <param name="context"></param>
    /// <param name="jobEnqueueService"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Authorize(Policy = "live:" + Permissions.RefTests.UpdateDetails)]
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    public static async Task<RefTestDto> UpdateRefTestDetailsAsync(
        UpdateRefTestDetailsInput input,
        RefTestManagementContext context,
        [Service] IJobEnqueueService jobEnqueueService,
        CancellationToken cancellationToken)
    {
        var current = await CheckEditRevisionAsync(context, input.Id, input.ExpectedRevision, cancellationToken);
        var refTest = await CommitEditAsync(context, current, cancellationToken, () =>
            RefTestUpdateHandler.UpdateDetailsAsync(
                input.Id, input.FirstName, input.LastName, input.Email, input.ResendInvitation,
                new EfRefTestUnitOfWork(context, jobEnqueueService), cancellationToken));
        return refTest.ToDto();
    }

    /// <summary>
    /// Update RefTest configuration (titleId, numberOfQuestions, maxTimeInMinutes, questionIds)
    /// </summary>
    /// <param name="input"></param>
    /// <param name="context"></param>
    /// <param name="ihfRulesQuestionsService"></param>
    /// <param name="cancellationToken"></param>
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
        CancellationToken cancellationToken)
    {
        try
        {
            RefTestDuration.Validate(input.MaxTimeInMinutes, null);
        }
        catch (RefTestValidationException ex)
        {
            throw new GraphQLException(ErrorBuilder.New().SetCode("INVALID_DURATION").SetMessage(ex.Message).Build());
        }

        var current = await CheckEditRevisionAsync(context, input.Id, input.ExpectedRevision, cancellationToken);

        // Title resolution is shared with creation and may stage a new title in this context, so it
        // runs here, before the use case saves.
        var resolved = input.Title.Id is null && input.Title.Name is not null
            ? await RefTestTitleResolution.ResolveOrCreateAsync(context, input.Title.Name, cancellationToken)
            : null;
        var titleId = input.Title.Id ?? resolved?.Id
            ?? throw new ArgumentException("Either Title.Id or Title.Name must be provided.");

        RefTest refTest;
        // The handler validates status and obtains questions before calling SaveChanges.
        // Once a save starts, a failure is no longer a proven precommit rejection.
        var saving = false;
        void OnSaving(object? sender, SavingChangesEventArgs args) => saving = true;
        context.SavingChanges += OnSaving;
        try
        {
            refTest = await CommitEditAsync(context, current, cancellationToken, () =>
                RefTestUpdateHandler.UpdateConfigurationAsync(
                    input.Id, titleId, input.NumberOfQuestions, input.MaxTimeInMinutes,
                    input.SpecificQuestionNumbers, input.RandomQuestions, ihfRulesQuestionsService,
                    new EfRefTestUnitOfWork(context, jobEnqueueService), cancellationToken));
        }
        catch (Exception ex) when (!saving)
        {
            // A later field in this request must not save this edit's guard or title.
            context.Entry(current).Property(test => test.Version).IsModified = false;
            if (resolved is not null && context.Entry(resolved).State == EntityState.Added)
                context.Entry(resolved).State = EntityState.Detached;
            if (ex is not RefTestValidationException) throw;
            throw new GraphQLException(ErrorBuilder.New().SetCode("INVALID_QUESTION_SELECTION")
                .SetMessage(ex.Message).Build());
        }
        finally
        {
            context.SavingChanges -= OnSaving;
        }

        await context.Entry(refTest).Reference(r => r.Title).LoadAsync(cancellationToken);
        return refTest.ToDto();
    }

    /// <summary>
    /// Extend time for an in-progress RefTest
    /// </summary>
    /// <param name="input"></param>
    /// <param name="context"></param>
    /// <param name="subscriptionService"></param>
    /// <param name="cancellationToken"></param>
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
        [Service] IHttpContextAccessor? httpContextAccessor = null)
    {
        var (receipt, previous) = await OperationReplay.OpenAsync(httpContextAccessor, context,
            nameof(ExtendRefTestTimeAsync), input, cancellationToken, timeProvider);
        if (previous == null)
        {
            try
            {
                var refTest = await RefTestUpdateHandler.ExtendTimeAsync(
                    input.Id, input.AdditionalMinutes, subscriptionService, timeProvider ?? TimeProvider.System,
                    new EfRefTestUnitOfWork(context, jobEnqueueService), cancellationToken,
                    () => receipt?.Stage("extended"));
                return refTest.ToDto();
            }
            catch (RefTestValidationException ex)
            {
                throw new GraphQLException(ErrorBuilder.New().SetCode("INVALID_DURATION").SetMessage(ex.Message).Build());
            }
            catch (DbUpdateException) when (receipt != null)
            {
                await OperationReplay.RecoverAsync(context, receipt, cancellationToken);
            }
        }

        var existing = await context.RefTests.AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.Id, cancellationToken)
            ?? throw new RefTestNotFoundException(input.Id);
        return existing.ToDto();
    }

    /// <summary>
    /// Update RefTest notification settings
    /// </summary>
    /// <param name="input"></param>
    /// <param name="context"></param>
    /// <param name="jobEnqueueService"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    [Authorize(Policy = "live:" + Permissions.RefTests.UpdateNotifications)]
    [Error<RefTestNotFoundException>]
    public static async Task<RefTestDto> UpdateRefTestNotificationSettingsAsync(
        UpdateRefTestNotificationSettingsInput input,
        RefTestManagementContext context,
        [Service] IJobEnqueueService jobEnqueueService,
        CancellationToken cancellationToken,
        [Service] EmailConfiguration? email = null,
        [Service] RefTestExpirationConfiguration? expiration = null,
        [Service] TimeProvider? timeProvider = null)
    {
        var current = await CheckEditRevisionAsync(context, input.Id, input.ExpectedRevision, cancellationToken);

        var refTest = await CommitEditAsync(context, current, cancellationToken, () =>
            RefTestUpdateHandler.UpdateNotificationSettingsAsync(
                input.Id, input.SendInvitationsAutomatically, input.SendResultsAutomatically,
                new EfRefTestUnitOfWork(context, jobEnqueueService), cancellationToken, email?.ScheduledDelayMinutes ?? 0,
                expiration?.ExpirationIfNotStarted, (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime));
        return refTest.ToDto();
    }

    /// <summary>
    /// Regenerate the access token for a pending or expired RefTest
    /// </summary>
    /// <param name="refTestId"></param>
    /// <param name="context"></param>
    /// <param name="jobEnqueueService"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Authorize(Policy = "live:" + Permissions.RefTests.RegenerateToken)]
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    public static async Task<RefTestDto> RegenerateRefTestTokenAsync(
        [ID<RefTestDto>] Guid refTestId,
        RefTestManagementContext context,
        [Service] IJobEnqueueService jobEnqueueService,
        CancellationToken cancellationToken)
    {
        var refTest = await RefTestUpdateHandler.RegenerateTokenAsync(
            refTestId, new EfRefTestUnitOfWork(context, jobEnqueueService), cancellationToken);
        return refTest.ToDto();
    }

    private static async Task<RefTest> CheckEditRevisionAsync(
        RefTestManagementContext context, Guid id, string? expectedRevision, CancellationToken cancellationToken)
    {
        // The unit of work uses the same tracked instance. EF checks its original version again at commit.
        var current = await context.RefTests.AsTracking().SingleOrDefaultAsync(test => test.Id == id, cancellationToken)
            ?? throw new RefTestNotFoundException(id);
        if (expectedRevision != current.Version.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new DbUpdateConcurrencyException();

        return current;
    }

    private static async Task<RefTest> CommitEditAsync(RefTestManagementContext context, RefTest current,
        CancellationToken cancellationToken, Func<Task<RefTest>> save)
    {
        var id = current.Id;
        var version = current.Version;
        // Only stage the guarded UPDATE after title resolution has succeeded.
        // Even a matching draft needs the guard when the only other write is an audit.
        context.Entry(current).Property(test => test.Version).IsModified = true;
        try
        {
            return await save();
        }
        catch (DbUpdateException error) when (error is not DbUpdateConcurrencyException)
        {
            // A competing audit insert can fail before the guarded update. Check the persisted
            // revision after rollback and keep the original failure for unrelated write errors.
            if (await context.RefTests.AsNoTracking().AnyAsync(row => row.Id == id && row.Version == version,
                    cancellationToken))
                throw;
            throw new DbUpdateConcurrencyException("The edit revision has changed.", error);
        }
    }
}
