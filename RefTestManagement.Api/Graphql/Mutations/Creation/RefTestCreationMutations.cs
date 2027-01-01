using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Resolvers;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Creation;

[MutationType]
public static partial class RefTestCreationMutations
{
    /// <summary>Largest number of users and of questions a single createRefTests request may ask for.</summary>
    /// <remarks>
    /// Each user can cost an upstream question-bank call and a database row, so an unbounded
    /// request lets one caller tie up the API and the IHF service.
    /// </remarks>
    internal const int MaxBatchSize = 200;

    /// <summary>
    /// Create RefTests for one or more users with the same configuration.
    /// Depending on the caller's permissions, the created RefTests may require approval before invitations can be sent.
    /// </summary>
    /// <param name="input">The input parameters for RefTest creation.</param>
    /// <param name="context">The database context for accessing RefTests and related entities.</param>
    /// <param name="ihfRulesQuestionsService">Service for fetching IHF Rules questions.</param>
    /// <param name="jobEnqueueService">Service for enqueuing job notifications.</param>
    /// <param name="subscriptionService">Service for managing subscriptions to RefTest creation events.</param>
    /// <param name="httpContextAccessor">Accessor for the current HTTP context.</param>
    /// <param name="loggerFactory">Factory for creating loggers.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <param name="timeProvider">Clock for a single confirmation instant across the batch.</param>
    /// <param name="resolver">Resolves settings and host status for this operation.</param>
    /// <param name="authorization">Checks both cached and live override grants.</param>
    /// <param name="verifier">Confirms that bypassing the approval queue is still authorized.</param>
    /// <returns>The result of the RefTest creation operation.</returns>
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    public static async Task<CreateRefTestsResult> CreateRefTestsAsync(
        CreateRefTestsInput input,
        RefTestManagementContext context,
        [Service] IIhfRulesQuestionsService ihfRulesQuestionsService,
        [Service] IJobEnqueueService jobEnqueueService,
        [Service] IRefTestSubscriptionService subscriptionService,
        [Service] IHttpContextAccessor httpContextAccessor,
        [Service] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null,
        [Service] ILivePermissionVerifier? verifier = null,
        [Service] Microsoft.AspNetCore.Authorization.IAuthorizationService? authorization = null,
        IResolverContext? resolver = null)
    {
        if (input.GroupRoster is not null)
            SettingsQueries.PreventCaching(httpContextAccessor);
        if (input.Users.Count > MaxBatchSize || input.NumberOfQuestions > MaxBatchSize)
            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage($"A single request can create at most {MaxBatchSize} RefTests with at most {MaxBatchSize} questions each.")
                .SetCode("REFTEST_BATCH_TOO_LARGE")
                .Build());

        var logger = loggerFactory.CreateLogger(nameof(RefTestCreationMutations));
        var user = httpContextAccessor.HttpContext?.User;
        var creator = user?.Identity?.IsAuthenticated == true && verifier is not null
            ? await RefTestCreationPolicy.ResolveForSessionAsync(user, verifier, cancellationToken)
            : RefTestCreationPolicy.Resolve(user) with { RequiresApproval = true };
        var correlationId = MutationErrorHandling.GetCorrelationId(httpContextAccessor);

        var result = new CreateRefTestsResult { TotalRequested = input.Users.Count };

        var canOverrideScoring = input.ScoringOverride is not null &&
            await RefTestCreationPolicy.CanOverrideScoringAsync(user, authorization);
        var canOverridePublication = input.PublicationOverride is not null &&
            await RefTestCreationPolicy.CanOverridePublicationAsync(user, authorization);
        var services = resolver?.Services ?? httpContextAccessor.HttpContext?.RequestServices;
        var handler = new CreateRefTestsHandler(ihfRulesQuestionsService, subscriptionService,
            timeProvider ?? TimeProvider.System, services?.GetService<FeatureAccess>(),
            canOverrideScoring, canOverridePublication,
            ct => RefTestCreationPolicy.CreationAccessAsync(user, authorization, ParticipantGroupPurpose.Standalone,
                input.ScoringOverride is not null, input.PublicationOverride is not null, ct));
        var command = new CreateRefTestsCommand(
            [.. input.Users.Select(user => new RefTestParticipant(user.FirstName, user.LastName, user.Email))],
            input.Title.Id ?? Guid.Empty, input.Title.Name, input.NumberOfQuestions, input.MaxTimeInMinutes,
            input.RandomQuestionsForEachUser, input.SpecificQuestionNumbers, input.SendAutomatedInvitations,
            input.SendAutomatedResults, input.ScheduledAt, creator.RequiresApproval, creator.Name, creator.Email,
            input.Schedule?.ToRequest(), new ScoringReview(input.ExpectedScoringDefaults?.ToRules(), input.ScoringOverride?.ToRules()),
            RefTestPublicationInput.ToReview(input.ExpectedPublicationDefaults, input.PublicationOverride),
            input.ExpectedCreationMarker, input.GroupRoster?.ToSelection());
        CreateRefTestsOutcome outcome;
        RefTestTitle? stagedTitle = null;
        try
        {
            outcome = await handler.HandleAsync(command, new EfRefTestUnitOfWork(context, jobEnqueueService, timeProvider),
                cancellationToken, ct => ResolveTitleAsync(input.Title, context, ct,
                    command.GroupRoster is null ? null : title => stagedTitle = title));
        }
        catch (GroupRosterException ex)
        {
            throw MutationErrorHandling.RosterError(ex);
        }
        catch (Exception ex) when (ex is SettingsValidationException or FixedQuestionSelectionException)
        {
            throw new GraphQLException(ErrorBuilder.New().SetCode(MutationErrorHandling.GetErrorCode(ex))
                .SetMessage(MutationErrorHandling.GetUserSafeMessage(ex)).Build());
        }
        catch (ScoringException ex)
        {
            throw new GraphQLException(ErrorBuilder.New().SetCode(MutationErrorHandling.GetErrorCode(ex))
                .SetMessage("Review the scoring rules and permissions.").Build());
        }
        catch (PublicationException ex)
        {
            throw new GraphQLException(ErrorBuilder.New().SetCode(MutationErrorHandling.GetErrorCode(ex))
                .SetMessage(MutationErrorHandling.GetUserSafeMessage(ex)).Build());
        }
        catch (RefTestValidationException ex)
        {
            throw new GraphQLException(ErrorBuilder.New()
                .SetCode(MutationErrorHandling.GetErrorCode(ex))
                .SetMessage("Check the opening, invitation and start deadline.")
                .Build());
        }
        catch (Exception ex) when (command.GroupRoster is not null && !cancellationToken.IsCancellationRequested)
        {
            // Standalone submissions have no receipt. A lost commit response or failed
            // notification must never look like a refusal that is safe to resubmit.
            GroupedCreationFailure(logger, ex.GetType().Name, correlationId);
            throw new GraphQLException(ErrorBuilder.New().SetCode("REFTEST_OUTCOME_UNKNOWN")
                .SetMessage("The outcome is unconfirmed. Check the RefTest list before creating more exams.").Build());
        }
        finally
        {
            // An all-row failure never reaches SaveChanges. A later mutation in the same
            // request must not accidentally persist a title from this abandoned batch.
            if (stagedTitle is not null && context.Entry(stagedTitle).State == EntityState.Added)
                context.Entry(stagedTitle).State = EntityState.Detached;
        }

        foreach (var failure in outcome.Failures)
        {
            result.Failed++;
            result.Errors.Add(new CreateRefTestsError
            {
                InputIndex = failure.InputIndex,
                User = new User(failure.Participant.FirstName, failure.Participant.LastName, failure.Participant.Email),
                ErrorMessage = command.GroupRoster is null ? ErrorMessage(failure) : "This RefTest could not be created."
            });
        }

        // An approval failure is one exception shared by the whole batch, so it is logged once.
        var approvalFailureLogged = false;
        foreach (var failure in outcome.Failures)
        {
            if (failure.Stage == CreateRefTestsFailureStage.ApprovalNotification)
            {
                if (approvalFailureLogged)
                    continue;
                approvalFailureLogged = true;
            }

            if (command.GroupRoster is not null)
                GroupedCreationFailure(logger, failure.Exception.GetType().Name, correlationId);
            else
                MutationErrorHandling.LogMutationFailure(
                    logger, failure.Exception, nameof(CreateRefTestsAsync), correlationId, failure.RefTestId);
        }

        result.SuccessfullyCreated = outcome.Created.Count;
        result.CreatedRefTests.AddRange(outcome.Created.Select(refTest => refTest.ToDto()));
        return result;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Grouped RefTest creation failed ({FailureType}). CorrelationId={CorrelationId}")]
    private static partial void GroupedCreationFailure(ILogger logger, string failureType, string correlationId);

    private static string ErrorMessage(CreateRefTestsFailure failure)
    {
        var message = MutationErrorHandling.GetUserSafeMessage(failure.Exception);
        return failure.Stage switch
        {
            CreateRefTestsFailureStage.ApprovalNotification => $"Approval notification could not be prepared: {message}",
            CreateRefTestsFailureStage.Invitation => $"Invitation email could not be prepared: {message}",
            _ => message
        };
    }

    // --- Helpers ------------------------------------------------------------
    /// <summary>
    /// Resolve RefTest title ID and value from input.
    /// If Title.Id is provided, it is used. Otherwise, a new title is created with the provided Name.
    /// </summary>
    /// <param name="titleInput">The input parameters for title resolution.</param>
    /// <param name="context">The database context for accessing RefTestTitles.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <param name="stage">Track an unsaved title until the source membership check and exam commit.</param>
    /// <returns>A tuple containing the title ID and value.</returns>
    /// <exception cref="ArgumentException">Thrown if neither Title.Id nor Title.Name is provided.</exception>
    private static async Task<(Guid Id, string? Value)> ResolveTitleAsync(
        Title titleInput,
        RefTestManagementContext context,
        CancellationToken cancellationToken,
        Action<RefTestTitle>? stage)
    {
        if (titleInput.Id is not null)
        {
            var existing = await context.RefTestTitles.FindAsync([titleInput.Id.Value], cancellationToken);
            return (titleInput.Id.Value, existing?.Value);
        }

        if (titleInput.Name is null)
            throw new ArgumentException("Either Title.Id or Title.Name must be provided.");

        var title = await RefTestTitleResolution.ResolveOrCreateAsync(
            context,
            titleInput.Name,
            cancellationToken,
            stageOnly: stage is not null);
        stage?.Invoke(title);
        return (title.Id, title.Value);
    }
}
