using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

public static class MutationErrorHandling
{
    /// <summary>Admit all targets before the first side effect, using a fresh snapshot for this field.</summary>
    public static async Task<SettingsSnapshot> RequireFeaturesAsync(FeatureAccess? access, int targetCount,
        CancellationToken ct, params SettingId[] required)
    {
        try
        {
            if (access is null) throw new SettingsValidationException(FeatureAccess.Unavailable);
            var snapshot = await access.ReadAsync(ct);
            var selection = snapshot.Values.Features;
            if (targetCount > 1) FeatureAccess.Require(selection, SettingId.FeatureBulkActions);
            FeatureAccess.Require(selection, required);
            return snapshot;
        }
        catch (SettingsValidationException ex)
        {
            throw new GraphQLException(ErrorBuilder.New().SetCode(GetErrorCode(ex))
                .SetMessage(GetUserSafeMessage(ex)).Build());
        }
    }

    public const string GenericFailure = "The request could not be completed. Please try again later.";
    public const string NotFoundFailure = "One or more requested RefTests could not be found.";

    // Unknown write outcomes must be reconciled by reading the library before another attempt.
    internal static string TemplateCode(Exception error, bool writing)
    {
        var code = error switch
        {
            TemplateStoreException conflict => conflict.Code,
            TemplateException refusal => refusal.Code,
            FixedQuestionSelectionException or SettingsValidationException => GetErrorCode(error),
            _ => null
        };
        return code switch
        {
            "TEMPLATE_CONFLICT" or "TEMPLATE_NOT_FOUND" or "TEMPLATE_NAME_TAKEN" or "TEMPLATE_FORBIDDEN"
                or "TEMPLATE_INVALID" or "TEMPLATE_UNREADABLE" or "FEATURE_DISABLED" or "SETTINGS_UNAVAILABLE"
                or "CREATION_DEFAULTS_STALE" or "REFTEST_PUBLICATION_INVALID" or "REFTEST_QUESTIONS_INVALID"
                or "REFTEST_QUESTIONS_MISSING" or "REFTEST_QUESTIONS_UNAVAILABLE" => code,
            _ => writing ? "TEMPLATE_UNCONFIRMED" : "TEMPLATE_UNAVAILABLE"
        };
    }

    public static string GetErrorCode(Exception exception) => exception switch
    {
        FixedQuestionSelectionException refusal => refusal.Code,
        SettingsValidationException { Code: FeatureAccess.Disabled } => FeatureAccess.Disabled,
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
        FixedQuestionSelectionException { Code: "REFTEST_QUESTIONS_INVALID" } => "Review the selected question numbers.",
        FixedQuestionSelectionException { Code: "REFTEST_QUESTIONS_MISSING" } => "Some selected questions are no longer available.",
        FixedQuestionSelectionException => "The selected questions could not be verified. Try again later.",
        SettingsValidationException { Code: FeatureAccess.Disabled } => "This action is currently disabled.",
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
