using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Authorization;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;
using RefTests = Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Services;

/// <summary>Allowlisted UI hints. A new catalog entry stays private until explicitly projected.</summary>
internal sealed record StaffCapabilities(int Version, string[] Actions, string[] ReportFormats)
{
    // The browser contract is independent of the catalog version. Old clients reject any unknown action.
    internal const int LegacyVersion = 2;
    internal const int TemplateVersion = 3;
    internal const int CurrentVersion = 4;

    internal static async Task<StaffCapabilities> ForAsync(IReadOnlySet<string> permissions, FeatureSelection features,
        int version = LegacyVersion)
    {
        // Use the ordinary task handler for wildcard semantics, with only the refreshed snapshot.
        // Mixing in stale cookie claims here could keep a revoked action visible.
        var principal = new ClaimsPrincipal(new ClaimsIdentity(permissions.Select(p => new Claim("permissions", p))));
        var requirements = Permissions.All.Select(p => new TaskPermissionRequirement(p)).ToArray();
        var context = new AuthorizationHandlerContext(requirements, principal, null);
        await new TaskPermissionHandler().HandleAsync(context);
        var grants = requirements.Except(context.PendingRequirements.OfType<TaskPermissionRequirement>())
            .Select(r => r.Permission).ToHashSet(StringComparer.Ordinal);
        bool Has(string permission) => grants.Contains(permission);

        List<string> actions = [];
        bool Offer(SettingId id, bool authorized)
        {
            if (!authorized || !features.Available(id)) return false;
            actions.Add(FeatureCatalog.Get(id).Action);
            return true;
        }

        var canViewSession = Has(RefTests.ViewExamSession) && Has(RefTests.ViewList);
        var canPropose = Has(RefTests.Create) && (Has(RefTests.Approve) || features.Available(FeatureSubmitForApproval));
        var standalone = Offer(FeatureCreateStandalone, canPropose);
        Offer(FeatureCreateBatch, standalone);
        var sessions = Offer(FeatureCreateSessions, canPropose && Has(RefTests.CreateExamSession));
        var additions = Offer(FeatureAddSessionEntries, canPropose && canViewSession && Has(RefTests.AddExamSessionEntries));
        var creating = standalone || sessions;
        if (version is TemplateVersion or CurrentVersion)
            Offer(FeatureTemplates, creating && Has(Permissions.Templates.View));
        if (version == CurrentVersion && Has(Permissions.ParticipantGroups.View))
        {
            Offer(FeatureManageParticipantGroups, Has(Permissions.ParticipantGroups.Edit));
            Offer(FeatureImportParticipantGroups, creating);
        }
        Offer(FeatureSubmitForApproval, creating || additions);
        Offer(FeaturePasteParticipants, creating || additions);
        Offer(FeatureSuggestTitles, Has(RefTests.ViewTitles));
        Offer(FeatureSearchQuestions, Has(Permissions.Questions.Search));
        var lookup = Offer(FeatureLookupQuestions, Has(Permissions.Questions.View));
        var configure = Offer(FeatureChangeConfiguration, Has(RefTests.UpdateConfiguration));
        var fixedSelection = Offer(FeatureChooseQuestions, creating || configure);
        Offer(FeaturePasteQuestions, fixedSelection && lookup);
        Offer(FeatureIndividualDraw, creating);
        Offer(FeatureRedrawQuestions, configure);
        Offer(FeatureCustomWindows, creating);
        Offer(FeatureCustomScoring, creating && Has(RefTests.ConfigureScoring));
        Offer(FeatureCustomPublication, creating && Has(RefTests.ConfigurePublication));

        var notifications = Offer(FeatureChangeNotifications, Has(RefTests.UpdateNotifications));
        Offer(FeatureMoveSessionWindow, canViewSession && Has(RefTests.RescheduleExamSession));
        Offer(FeatureGrantExtraTime, Has(RefTests.ExtendTime));
        var soft = Offer(FeatureSoftReset, Has(RefTests.Reset));
        var hard = Offer(FeatureHardReset, Has(RefTests.Reset));
        var revive = Offer(FeatureRevive, Has(RefTests.Revive));
        var rotate = Offer(FeatureRotateLink, Has(RefTests.RegenerateToken) || soft);
        // A replacement window can also be supplied on a single reset or revival from the list.
        Offer(FeatureMoveAttemptWindow, Has(RefTests.Reschedule) && (Has(RefTests.ViewDetail) || soft || hard || revive));
        var delete = Offer(FeatureDeleteTests, Has(RefTests.Delete));
        Offer(FeatureStaffQuestionReview, Has(RefTests.ViewDetail) && Has(RefTests.ViewDetailQuestions));
        Offer(FeatureStaffLiveUpdates, Has(RefTests.ViewList) || Has(RefTests.ViewDetail));
        Offer(FeatureAuditBrowser, Has(Permissions.AuditLogs.View));
        Offer(FeatureColumnPreferences, Has(RefTests.ViewList));

        // Dispatch availability lets staff distinguish an accepted request from an immediate send.
        // Notification fan-out, recipients and the underlying format switches remain private.
        var autoInvitations = Offer(FeatureNewAutoInvitations, creating || notifications);
        var invitations = Offer(FeatureRequestInvitations, Has(RefTests.SendInvitations));
        Offer(FeatureDispatchInvitations, invitations || autoInvitations || rotate || hard || revive);
        var autoResults = Offer(FeatureNewAutoResults, creating || notifications);
        var results = Offer(FeatureRequestResults, Has(RefTests.SendResults));
        Offer(FeatureDispatchResults, results || autoResults);
        Offer(FeatureBulkActions, Has(RefTests.Approve) || soft || hard || revive || delete || invitations || results);

        List<string> formats = [];
        if (Offer(FeatureRequestReports, Has(RefTests.SendReport)))
        {
            if (features.Available(FeatureReportPdf)) formats.Add("PDF");
            if (features.Available(FeatureReportExcel)) formats.Add("XLSX");
        }
        return new(version, [.. actions], [.. formats]);
    }
}
