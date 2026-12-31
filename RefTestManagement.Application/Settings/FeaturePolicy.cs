using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>Installation-wide restrictions. Callers must still establish identity, permissions and exam eligibility.</summary>
public static class FeaturePolicy
{
    /// <summary>Validate choices on the actual command, independently of any client hints or defaults marker.</summary>
    public static void RequireCreation(FeatureSelection selection, bool inSession, int count,
        bool requiresApproval, bool fixedQuestions, bool individualDraw, bool automaticInvitations,
        bool automaticResults, DateTime? scheduledAt, RefTestScheduleRequest? schedule, int validitySeconds,
        bool scoringOverride, bool publicationOverride)
    {
        FeatureAccess.Require(selection, inSession ? FeatureCreateSessions : FeatureCreateStandalone);
        if (!inSession && count > 1) FeatureAccess.Require(selection, FeatureCreateBatch);
        if (requiresApproval) FeatureAccess.Require(selection, FeatureSubmitForApproval);
        if (fixedQuestions) FeatureAccess.Require(selection, FeatureChooseQuestions);
        if (individualDraw) FeatureAccess.Require(selection, FeatureIndividualDraw);
        if (automaticInvitations) FeatureAccess.Require(selection, FeatureNewAutoInvitations);
        if (automaticResults) FeatureAccess.Require(selection, FeatureNewAutoResults);
        if (scoringOverride) FeatureAccess.Require(selection, FeatureCustomScoring);
        if (publicationOverride) FeatureAccess.Require(selection, FeatureCustomPublication);

        // The schedule form posts the reviewed validity even if the organizer changes nothing.
        // A zone alone changes display, not an instant. Legacy scheduledAt is always a custom opening.
        if (scheduledAt.HasValue || schedule is { } window &&
            (window.OpensAt.HasValue || window.StartBefore.HasValue || window.InvitationAt.HasValue ||
             window.Mode is not (InvitationMode.Disabled or InvitationMode.AsSoonAsEligible) ||
             window.Validity is { } validity && validity != TimeSpan.FromSeconds(validitySeconds)))
            FeatureAccess.Require(selection, FeatureCustomWindows);
    }

    /// <summary>New roster places inherit the sitting's frozen policies and are independent of new sittings.</summary>
    public static void RequireAddition(FeatureSelection selection, bool requiresApproval)
    {
        FeatureAccess.Require(selection, FeatureAddSessionEntries);
        if (requiresApproval) FeatureAccess.Require(selection, FeatureSubmitForApproval);
    }

    public static void Validate(FeatureSelection selection)
    {
        // Dispatch can be paused independently. Accepting a report with no possible attachment is invalid.
        if (selection[FeatureRequestReports] && !selection[FeatureReportPdf] && !selection[FeatureReportExcel])
            throw new SettingsValidationException("REPORT_FORMAT_REQUIRED", FeatureRequestReports);
    }

    public static bool Available(this FeatureSelection selection, SettingId id)
    {
        if (!selection[id]) return false;
        var definition = FeatureCatalog.Get(id);
        return definition.Requires.All(selection.Available)
            && (definition.AnyOf.IsEmpty || definition.AnyOf.Any(selection.Available));
    }
}
