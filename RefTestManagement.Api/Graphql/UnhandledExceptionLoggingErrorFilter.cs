using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;

namespace Handball.Belgium.RefTestManagement.Api.Graphql;

/// <summary>Separate public protocol errors from operator diagnostics. Never forward provider extensions.</summary>
public sealed class UnhandledExceptionLoggingErrorFilter(
    ILogger<UnhandledExceptionLoggingErrorFilter> logger) : IErrorFilter
{
    public IError OnError(IError error)
    {
        if (error.Exception is { } failure)
            OperationalDiagnostic.Write(logger, OperationalDiagnostic.Classify(failure, DiagnosticCode.RequestFailed),
                DiagnosticOperation.GraphQL);
        return Project(error);
    }

    // Error conventions expose certain exceptions as typed data. Only replace their message
    // resolver, preserving the union member and every other field in the response.
    private static FieldDelegate FilterTypedMessages(FieldDelegate next) => context =>
    {
        if (context.Selection.Field.Name == "message" &&
            context.Parent<object>() is Exception error &&
            error is RefTestNotFoundException or RefTestValidationException or InvalidRefTestStatusException)
        {
            context.Result = MutationErrorHandling.GetUserSafeMessage(error);
            return default;
        }
        return next(context);
    };

    internal static IRequestExecutorBuilder Register(IRequestExecutorBuilder builder) =>
        builder.AddErrorFilter<ConcurrencyErrorFilter>()
            .AddErrorFilter<UnhandledExceptionLoggingErrorFilter>()
            .ModifyRequestOptions(options => options.IncludeExceptionDetails = false)
            .UseField(FilterTypedMessages)
            .UseRequest(next => async context =>
            {
                await next(context);
                // Document validation can return before resolver error filters. Keep the original
                // result, HTTP status, cleanup and stream lifetime. Projection never logs a second time.
                ProjectErrors(context.Result);
            })
            .UseDefaultPipeline();

    private static void ProjectErrors(IExecutionResult? result)
    {
        if (result is OperationResult { Errors.Count: > 0 } operation)
            operation.Errors = operation.Errors.ConvertAll(Project);
        else if (result is OperationResultBatch batch)
            foreach (var item in batch.Results)
                ProjectErrors(item);
    }

    private static IError Project(IError error)
    {
        var result = ErrorBuilder.New();
        if (error.Exception is not null)
            result.SetMessage(MutationErrorHandling.GenericFailure);
        else
        {
            // Coercion and validation errors can include submitted variables even without an exception.
            var code = PublicCode(error.Code);
            if (code is not null)
                result.SetCode(code);
            result.SetMessage(PublicMessage(error.Message));

            if (code == "AUTH_NOT_AUTHORIZED" && error.Extensions?.GetValueOrDefault("scope") is "SESSION_PUBLICATION")
                result.SetExtension("scope", "SESSION_PUBLICATION");
            if (code == GroupRosterException.ReviewRequired &&
                error.Extensions?.GetValueOrDefault("problems") is Dictionary<string, object>[] problems)
                result.SetExtension("problems", ProjectProblems(problems));
        }

        // Aliases belong only in the protocol response path, never in the log record.
        return WithCoordinates(result.Build(), error);
    }

    internal static IError WithCoordinates(IError result, IError source)
    {
        if (source.Path is { } path)
            result = result.WithPath(path);
        if (source.Locations is { } locations)
            result = result.WithLocations(locations);
        return result;
    }

    private static Dictionary<string, object>[] ProjectProblems(Dictionary<string, object>[] problems) =>
        problems.Where(problem => problem is not null &&
                problem.GetValueOrDefault("code") is RosterValidation.Capacity or RosterValidation.InvalidKey
                    or RosterValidation.InvalidContact or RosterValidation.Duplicate or RosterValidation.SharedMailbox
                    or RosterValidation.Namesake or RosterValidation.InvalidResolution
                    or GroupRosterSelection.InvalidBinding or GroupRosterSelection.RepeatedSource &&
                problem.GetValueOrDefault("positions") is int[] positions &&
                positions.Length <= RosterValidation.Limit &&
                positions.All(index => index is >= 0 and < RosterValidation.Limit))
            .Select(problem => new Dictionary<string, object>
            {
                ["code"] = problem["code"],
                ["positions"] = ((int[])problem["positions"]).ToArray()
            }).ToArray();

    // Protocol codes and public wording are separate closed sets. A known code is not proof
    // that the associated message, extensions or nested cause are safe.
    private static string? PublicCode(string? code) => code switch
    {
        ConcurrencyErrorFilter.ErrorCode or "AUTH_NOT_AUTHORIZED" or "AUTH_NOT_AUTHENTICATED"
            or "SETTINGS_UNAVAILABLE" or "CREATION_DEFAULTS_STALE" or "FEATURE_DISABLED"
            or "EXAM_SESSION_CHANGED" or "EXAM_SESSION_INVALID" or "EXAM_SESSION_WINDOW_CLOSED"
            or "EXAM_SESSION_LOCKED" or "EXAM_SESSION_STALE" or "EXAM_SESSION_RETRY_UNAVAILABLE"
            or "EXAM_SESSION_RETRYABLE" or "TEMPLATE_CONFLICT" or "TEMPLATE_NOT_FOUND"
            or "TEMPLATE_NAME_TAKEN" or "TEMPLATE_FORBIDDEN" or "TEMPLATE_INVALID" or "TEMPLATE_UNREADABLE"
            or "TEMPLATE_UNCONFIRMED" or "TEMPLATE_UNAVAILABLE" or "GROUP_INVALID" or "GROUP_FORBIDDEN"
            or "GROUP_STORAGE_REQUIRED" or "GROUP_CONFIRM_DISTINCT" or "GROUP_DUPLICATE" or "GROUP_STALE"
            or "GROUP_NAME_TAKEN" or "GROUP_OUTCOME_UNKNOWN" or "GROUP_UNAVAILABLE"
            or GroupRosterException.Stale or GroupRosterException.Unavailable or GroupRosterException.ReviewRequired
            or "RECIPIENT_STALE" or "RECIPIENT_REVIEW_REQUIRED" or "RECIPIENT_CONFIRMATION_REQUIRED"
            or "RECIPIENT_INVITATION_UNAVAILABLE" or "RECIPIENT_INVALID" or "REFTEST_SCHEDULE_CONFLICT"
            or "REFTEST_QUESTIONS_INVALID" or "REFTEST_QUESTIONS_MISSING" or "REFTEST_QUESTIONS_UNAVAILABLE"
            or "REFTEST_SCORING_STALE" or "REFTEST_SCORING_FORBIDDEN" or "REFTEST_SCORING_INVALID"
            or "REFTEST_SCORING_UNAVAILABLE" or "REFTEST_PUBLICATION_STALE" or "REFTEST_PUBLICATION_CONFLICT"
            or "REFTEST_PUBLICATION_FORBIDDEN" or "REFTEST_PUBLICATION_INVALID" or "REFTEST_WINDOW_CLOSED"
            or "REFTEST_SCHEDULE_STALE" or "REFTEST_FORBIDDEN" or "REFTEST_SCHEDULE_INVALID"
            or "REFTEST_INVALID_STATUS" or "REFTEST_NOT_FOUND" or "REFTEST_FAILED" or "REFTEST_BATCH_TOO_LARGE"
            or "REFTEST_OUTCOME_UNKNOWN" => code,
        _ => null
    };

    private static string PublicMessage(string message) => message switch
    {
        ConcurrencyErrorFilter.Guidance or MutationErrorHandling.NotFoundFailure
            or "The current user is not authorized to access this resource."
            or "You do not have permission to view this sitting."
            or "The RefTest changed. Refresh its publication details."
            or "The RefTest changed. Refresh its results."
            or "The RefTest changed. Refresh before reviewing its schedule."
            or "The settings are temporarily unavailable. Try again."
            or "The template request could not be completed."
            or "The group request could not be completed."
            or "Refresh the RefTest and check its current details before trying again."
            or "The session changed while loading. Refresh the session."
            or "Review the publication preview and permissions."
            or "The result could not be calculated. Please try again."
            or "A single request can create at most 200 RefTests with at most 200 questions each."
            or "Review the scoring rules and permissions."
            or "Check the opening, invitation and start deadline."
            or "The outcome is unconfirmed. Check the RefTest list before creating more exams."
            or "Review the selected groups before creating exams."
            or "Review the submitted rows before creating exams."
            or "Check the session and roster inputs."
            or "Check the invitation and exam dates."
            or "The start deadline for this session has passed."
            or "The roster is closed to additions."
            or "Refresh the session before submitting again."
            or "The selected entries cannot be retried."
            or "The submission is invalid."
            or "The outcome is unconfirmed. Resubmit with the same request ID."
            or "Specify either first or last, between 1 and 100."
            or "Refresh the RefTest and review the current participant details."
            or "No change was saved. Contact the privacy owner for private review."
            or "Confirm this correction is for the same participant."
            or "A replacement invitation is unavailable. Refresh before deciding how to proceed."
            or "Review the participant details."
            or "Review the selected question numbers."
            or "Some selected questions are no longer available."
            or "The selected questions could not be verified. Try again later."
            or "This action is currently disabled."
            or "Review the updated exam defaults."
            or "Exam defaults are temporarily unavailable."
            or "Review the publication rules and permissions."
            or "The start window has closed. Reschedule before trying again."
            or "The RefTest changed or delivery is in progress. Refresh before trying again."
            or "You do not have permission for this action." => message,
        _ when MutationErrorHandling.IsReviewedDomainMessage(message) => message,
        _ => MutationErrorHandling.GenericFailure
    };
}
