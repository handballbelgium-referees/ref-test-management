using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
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

    internal static string GroupCode(Exception error, bool writing) => error switch
    {
        ParticipantGroupException { Code: "GROUP_INVALID" or "GROUP_FORBIDDEN" or "GROUP_STORAGE_REQUIRED"
            or "GROUP_CONFIRM_DISTINCT" or "GROUP_DUPLICATE" or "GROUP_STALE" or "GROUP_NAME_TAKEN"
            or "GROUP_OUTCOME_UNKNOWN" } refusal => refusal.Code,
        SettingsValidationException => GetErrorCode(error),
        _ => writing ? "GROUP_OUTCOME_UNKNOWN" : "GROUP_UNAVAILABLE"
    };

    internal static GraphQLException RosterError(GroupRosterException refusal)
    {
        var error = ErrorBuilder.New();
        switch (refusal.Code)
        {
            case GroupRosterException.Stale:
            case GroupRosterException.Unavailable:
                error.SetCode(refusal.Code).SetMessage("Review the selected groups before creating exams.");
                break;
            case GroupRosterException.ReviewRequired:
                // Project only known categories and row ordinals. Never serialize the submitted roster.
                var problems = refusal.Problems
                    .Where(problem => problem.Code is RosterValidation.Capacity or RosterValidation.InvalidKey
                        or RosterValidation.InvalidContact or RosterValidation.Duplicate or RosterValidation.SharedMailbox
                        or RosterValidation.Namesake or RosterValidation.InvalidResolution
                        or GroupRosterSelection.InvalidBinding or GroupRosterSelection.RepeatedSource)
                    .Select(problem => new Dictionary<string, object>
                    {
                        ["code"] = problem.Code,
                        ["positions"] = problem.Positions.ToArray()
                    }).ToArray();
                error.SetCode(refusal.Code).SetMessage("Review the submitted rows before creating exams.")
                    .SetExtension("problems", problems);
                break;
            default:
                error.SetCode("REFTEST_FAILED").SetMessage(GenericFailure);
                break;
        }
        return new GraphQLException(error.Build());
    }

    public static string GetErrorCode(Exception exception) => exception switch
    {
        RecipientCorrectionException { Code: RecipientCorrectionException.Stale or RecipientCorrectionException.Review
            or RecipientCorrectionException.Confirmation or RecipientCorrectionException.Unavailable
            or RecipientCorrectionException.Invalid } correction => correction.Code,
        FixedQuestionSelectionException { Code: "REFTEST_QUESTIONS_INVALID" or "REFTEST_QUESTIONS_MISSING"
            or "REFTEST_QUESTIONS_UNAVAILABLE" } refusal => refusal.Code,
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
        RecipientCorrectionException { Code: RecipientCorrectionException.Stale } =>
            "Refresh the RefTest and review the current participant details.",
        RecipientCorrectionException { Code: RecipientCorrectionException.Review } =>
            "No change was saved. Contact the privacy owner for private review.",
        RecipientCorrectionException { Code: RecipientCorrectionException.Confirmation } =>
            "Confirm this correction is for the same participant.",
        RecipientCorrectionException { Code: RecipientCorrectionException.Unavailable } =>
            "A replacement invitation is unavailable. Refresh before deciding how to proceed.",
        RecipientCorrectionException => "Review the participant details.",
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
        // These domain exceptions currently carry text, not a reason enum. Only a reviewed
        // literal on the exact domain type is public. A subclass may override Message.
        RefTestValidationException when exception.GetType() == typeof(RefTestValidationException) =>
            ValidationMessage(exception.Message),
        InvalidRefTestStatusException when exception.GetType() == typeof(InvalidRefTestStatusException) =>
            StatusMessage(exception.Message),
        RefTestNotFoundException => NotFoundFailure,
        _ => GenericFailure
    };

    internal static bool IsReviewedDomainMessage(string message) =>
        ValidationMessage(message) != GenericFailure || StatusMessage(message) != GenericFailure;

    private static string ValidationMessage(string message) => message switch
    {
        "A rejection reason is required." or "Rejection reason is required" or
        "A replacement window requires one attempt and its current version." or
        "Supply an expected version only with a replacement window." or
        "A replacement window is only allowed after the start deadline." or
        "Select token regeneration to issue a new invitation." or "Select a valid reset type." or
        "Choose a valid time zone." or "Choose a valid IANA time zone or UTC." or
        "Check the schedule and automatic invitation settings." or
        "A new opening cannot be in the past." or "The invitation time must match the invitation mode." or
        "Choose either a fixed deadline or a validity interval." or
        "Specify the deadline or validity when editing a schedule." or
        "Choose a positive whole-second interval within range." or
        "The last-start deadline must be in the future." or
        "The time or offset does not exist in the selected time zone." or
        "The start deadline must follow opening." or "The validity interval must match the start window." or
        "A time zone is required." or "The invitation time does not match the delivery mode or opening." or
        "Schedule instants must be supported whole UTC seconds." => message,
        _ => GenericFailure
    };

    private static string StatusMessage(string message) => message switch
    {
        "Only an unstarted RefTest can be rescheduled." or
        "Only an approved pending RefTest can be invited." or
        "Only an outstanding or rejected RefTest can be approved." or
        "Only RefTests in PendingApproval or Rejected status can be approved" or
        "Only RefTests in PendingApproval status can be rejected" or
        "Participant details are fixed for an exam session." or "Participant details are fixed for this RefTest." or
        "Cannot update participant details for in-progress or completed tests" or
        "Cannot correct the recipient after the test has started." or
        "Cannot update test configuration for in-progress or completed tests" or
        "Can only extend time for in-progress tests" or "Can only regenerate token for pending or expired tests" or
        "A published result must be preserved. Create a new RefTest instead." or
        "Cannot reset a pending or expired test - it's already in initial state when state is pending, when expired use revive instead" or
        "Can only revive expired tests" => message,
        _ => GenericFailure
    };

    // Keep existing resolver signatures. Only the server-owned scope can supply the reference.
    public static string GetCorrelationId(IHttpContextAccessor? httpContextAccessor) =>
        DiagnosticReference.Current.Value;

    public static void LogMutationFailure(
        ILogger logger,
        Exception exception,
        string operationName,
        string correlationId,
        Guid? refTestId = null)
    {
        var operation = operationName switch
        {
            "CreateRefTestsAsync" => DiagnosticOperation.Creation,
            "ApproveRefTestsAsync" or "RejectRefTestsAsync" => DiagnosticOperation.Approval,
            "DeleteRefTestsAsync" => DiagnosticOperation.Deletion,
            "ResetRefTestsAsync" or "ReviveRefTestsAsync" => DiagnosticOperation.Reset,
            "SendInvitationsAsync" => DiagnosticOperation.Invitation,
            "SendResultsAsync" => DiagnosticOperation.Results,
            "SendReportAsync" => DiagnosticOperation.Report,
            _ => DiagnosticOperation.Mutation
        };
        var code = exception switch
        {
            RefTestScheduleConflictException => DiagnosticCode.ConcurrencyConflict,
            RefTestValidationException or InvalidRefTestStatusException or RefTestExpiredException
                or RefTestNotFoundException or UnauthorizedAccessException => DiagnosticCode.ValidationRefused,
            _ => OperationalDiagnostic.Classify(exception, DiagnosticCode.RequestFailed)
        };
        var outcome = code switch
        {
            DiagnosticCode.ConcurrencyConflict => DiagnosticOutcome.Conflict,
            DiagnosticCode.ValidationRefused => DiagnosticOutcome.Refused,
            _ => DiagnosticOutcome.Failed
        };
        OperationalDiagnostic.Write(logger, code, operation, outcome,
            outcome == DiagnosticOutcome.Failed ? LogLevel.Error : LogLevel.Warning);
    }
}
