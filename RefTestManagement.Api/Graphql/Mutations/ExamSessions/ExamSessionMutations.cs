using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Resolvers;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.ExamSessions;

[MutationType]
public static partial class ExamSessionMutations
{
    /// <summary>Confirm a reviewed roster and resolve its shared invitation and start times once.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.CreateExamSession)]
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    public static Task<ExamSessionReceipt> CreateExamSessionAsync(
        CreateExamSessionInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken cancellationToken)
    {
        if (input.GroupRoster is not null)
            SettingsQueries.PreventCaching(context.Service<IHttpContextAccessor>());
        return SubmitAsync(context, user, handler => handler.HandleAsync(input.ToCommand(), cancellationToken), cancellationToken,
            customScoring: input.ScoringOverride is not null, customPublication: input.PublicationOverride is not null);
    }

    /// <summary>Add reviewed rows to the expected version of an open roster.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.AddExamSessionEntries)]
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewExamSession)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewList)]
    public static Task<ExamSessionReceipt> AddExamSessionEntriesAsync(
        AddExamSessionEntriesInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken cancellationToken) =>
        SubmitAsync(context, user, handler => handler.HandleAsync(input.ToCommand(), cancellationToken), cancellationToken);

    /// <summary>Retry only confirmed, still-eligible failures with their original participant details.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.RetryExamSessionEntries)]
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewExamSession)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewList)]
    public static Task<ExamSessionReceipt> RetryExamSessionEntriesAsync(
        RetryExamSessionEntriesInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken cancellationToken) =>
        SubmitAsync(context, user, handler => handler.HandleAsync(input.ToCommand(), cancellationToken), cancellationToken);

    private static async Task<ExamSessionReceipt> SubmitAsync(
        IResolverContext context, ClaimsPrincipal user, Func<ExamSessionCreationHandler, Task<ExamSessionCreationOutcome>> submit,
        CancellationToken cancellationToken, bool customScoring = false, bool customPublication = false)
    {
        // The operation policies run on every request. The use case obtains the current
        // organizer decision before looking for a saved receipt, even on transport replay.
        var handler = new ExamSessionCreationHandler(
            context.Service<IIhfRulesQuestionsService>(),
            context.Service<IRefTestSubscriptionService>(),
            context.Service<IExamSessionRetryMatcher>(),
            context.Service<TimeProvider>(),
            async (_, ct) =>
            {
                var organizer = await RefTestCreationPolicy.ResolveForSessionAsync(user, context.Service<ILivePermissionVerifier>(), ct);
                return organizer with
                {
                    CanOverrideScoring = customScoring && await RefTestCreationPolicy.CanOverrideScoringAsync(
                        user, context.Service<Microsoft.AspNetCore.Authorization.IAuthorizationService>()),
                    CanOverridePublication = customPublication && await RefTestCreationPolicy.CanOverridePublicationAsync(
                        user, context.Service<Microsoft.AspNetCore.Authorization.IAuthorizationService>())
                };
            },
            () => context.Service<IExamSessionUnitOfWork>(),
            context.Service<RefTestExpirationConfiguration>(), context.Services.GetService<FeatureAccess>(),
            ct => RefTestCreationPolicy.CreationAccessAsync(user,
                context.Service<Microsoft.AspNetCore.Authorization.IAuthorizationService>(),
                ParticipantGroupPurpose.Session, customScoring, customPublication, ct));

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ExamSessionReceipt.From(await submit(handler));
        }
        catch (GroupRosterException ex)
        {
            throw MutationErrorHandling.RosterError(ex);
        }
        catch (ScoringException ex)
        {
            throw Error(MutationErrorHandling.GetErrorCode(ex), "Review the scoring rules and permissions.");
        }
        catch (Exception ex) when (ex is PublicationException or SettingsValidationException or FixedQuestionSelectionException)
        {
            throw Error(MutationErrorHandling.GetErrorCode(ex), MutationErrorHandling.GetUserSafeMessage(ex));
        }
        catch (ExamSessionSubmissionException ex)
        {
            throw ex.Error switch
            {
                ExamSessionSubmissionError.Invalid => Error("EXAM_SESSION_INVALID", "Check the session and roster inputs."),
                ExamSessionSubmissionError.InvalidSchedule => Error("REFTEST_SCHEDULE_INVALID", "Check the invitation and exam dates."),
                ExamSessionSubmissionError.WindowClosed => Error("EXAM_SESSION_WINDOW_CLOSED", "The start deadline for this session has passed."),
                ExamSessionSubmissionError.Locked => Error("EXAM_SESSION_LOCKED", "The roster is closed to additions."),
                ExamSessionSubmissionError.Conflict => Error("EXAM_SESSION_STALE", "Refresh the session before submitting again."),
                ExamSessionSubmissionError.RetryUnavailable => Error("EXAM_SESSION_RETRY_UNAVAILABLE", "The selected entries cannot be retried."),
                _ => Error("EXAM_SESSION_INVALID", "The submission is invalid.")
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // A publication or transport failure may happen after COMMIT. Never fabricate
            // failed rows. The caller can safely reconcile by replaying the same request ID.
            SubmissionUnconfirmed(context.Service<ILoggerFactory>().CreateLogger(nameof(ExamSessionMutations)),
                ex.GetType().Name);
            throw Error("EXAM_SESSION_RETRYABLE", "The outcome is unconfirmed. Resubmit with the same request ID.");
        }
    }

    private static GraphQLException Error(string code, string message) =>
        new(ErrorBuilder.New().SetCode(code).SetMessage(message).Build());

    [LoggerMessage(Level = LogLevel.Warning, Message = "Exam session submission outcome unconfirmed ({FailureType}).")]
    private static partial void SubmissionUnconfirmed(ILogger logger, string failureType);
}
