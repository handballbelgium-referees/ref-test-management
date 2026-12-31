using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

public static class MutationErrorHandling
{
    public const string GenericFailure = "The request could not be completed. Please try again later.";
    public const string NotFoundFailure = "One or more requested RefTests could not be found.";

    public static string GetErrorCode(Exception exception) => exception switch
    {
        SettingsValidationException { Code: "CREATION_DEFAULTS_STALE" } => "CREATION_DEFAULTS_STALE",
        SettingsValidationException => "SETTINGS_UNAVAILABLE",
        ScoringException { Error: ScoringError.Stale } => "REFTEST_SCORING_STALE",
        ScoringException { Error: ScoringError.Forbidden } => "REFTEST_SCORING_FORBIDDEN",
        ScoringException => "REFTEST_SCORING_INVALID",
        PublicationException { Error: PublicationError.Stale } => "REFTEST_PUBLICATION_STALE",
        PublicationException { Error: PublicationError.Forbidden } => "REFTEST_PUBLICATION_FORBIDDEN",
        PublicationException => "REFTEST_PUBLICATION_INVALID",
        RefTestExpiredException => "REFTEST_WINDOW_CLOSED",
        RefTestScheduleConflictException or DbUpdateConcurrencyException => "REFTEST_SCHEDULE_STALE",
        UnauthorizedAccessException => "REFTEST_FORBIDDEN",
        RefTestValidationException => "REFTEST_SCHEDULE_INVALID",
        InvalidRefTestStatusException => "REFTEST_INVALID_STATUS",
        RefTestNotFoundException => "REFTEST_NOT_FOUND",
        _ => "REFTEST_FAILED"
    };

    public static string GetUserSafeMessage(Exception exception) => exception switch
    {
        SettingsValidationException { Code: "CREATION_DEFAULTS_STALE" } => "Review the updated exam defaults.",
        SettingsValidationException => "Exam defaults are temporarily unavailable.",
        PublicationException => "Review the publication rules and permissions.",
        RefTestExpiredException => "The start window has closed. Reschedule before trying again.",
        RefTestScheduleConflictException or DbUpdateConcurrencyException =>
            "The RefTest changed or delivery is in progress. Refresh before trying again.",
        UnauthorizedAccessException => "You do not have permission for this action.",
        RefTestValidationException => exception.Message,
        InvalidRefTestStatusException => exception.Message,
        ArgumentException => exception.Message,
        RefTestNotFoundException => NotFoundFailure,
        _ => GenericFailure
    };

    public static string GetCorrelationId(IHttpContextAccessor? httpContextAccessor) =>
        httpContextAccessor?.HttpContext?.TraceIdentifier ?? "(none)";

    public static void LogMutationFailure(
        ILogger logger,
        Exception exception,
        string operationName,
        string correlationId,
        Guid? refTestId = null)
    {
        logger.LogError(
            LogRedaction.MaskEmails(exception),
            "Mutation {OperationName} failed for RefTest {RefTestId}. CorrelationId={CorrelationId}",
            operationName,
            refTestId ?? Guid.Empty,
            correlationId);
    }
}
