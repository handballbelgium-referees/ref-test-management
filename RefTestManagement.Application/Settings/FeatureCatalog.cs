using System.Collections.Immutable;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>When a change takes effect. Each action also has its own localized off-state explanation.</summary>
public enum FeatureImpactKind { Creation, StaffAction, Browser, Read, Admission, Dispatch, Attachment }

public sealed record FeatureDefinition(SettingId Id, string Group, string Owner, bool DefaultEnabled,
    FeatureImpactKind Impact, string Test, ImmutableArray<SettingId> Requires, ImmutableArray<SettingId> AnyOf)
{
    public string Action { get; } = Id.ToString()["Feature".Length..];
    public string Key => $"Features:{Action}";
    public string Retirement => "DrainBeforeRemoval";
}

/// <summary>Stable registrations shared by both roles. Prerequisites affect availability, never saved choices.</summary>
public static class FeatureCatalog
{
    public const int Version = 4;

    public static ImmutableArray<FeatureDefinition> All { get; } =
    [
        new(FeatureCreateStandalone, "Creation", "Exam operations", true, FeatureImpactKind.Creation,
            "FeatureCreationTests", [], []),
        new(FeatureCreateBatch, "Creation", "Exam operations", true, FeatureImpactKind.Creation,
            "FeatureCreationTests", [FeatureCreateStandalone], []),
        new(FeatureCreateSessions, "Creation", "Exam operations", true, FeatureImpactKind.Creation,
            "FeatureCreationTests", [], []),
        new(FeatureAddSessionEntries, "Creation", "Exam operations", true, FeatureImpactKind.Creation,
            "FeatureCreationTests", [], []),
        new(FeatureSubmitForApproval, "Creation", "Exam operations", true, FeatureImpactKind.Creation,
            "FeatureCreationTests", [], [FeatureCreateStandalone, FeatureCreateSessions, FeatureAddSessionEntries]),
        new(FeaturePasteParticipants, "Creation", "Exam operations", true, FeatureImpactKind.Browser,
            "FeatureCoverageTests", [], [FeatureCreateStandalone, FeatureCreateSessions, FeatureAddSessionEntries]),
        new(FeatureSuggestTitles, "Creation", "Exam operations", true, FeatureImpactKind.Read,
            "FeatureReadTests", [], []),
        new(FeatureSearchQuestions, "Questions", "Exam design", true, FeatureImpactKind.Read,
            "FeatureReadTests", [], []),
        new(FeatureLookupQuestions, "Questions", "Exam design", true, FeatureImpactKind.Read,
            "FeatureReadTests", [], []),
        new(FeaturePasteQuestions, "Questions", "Exam design", true, FeatureImpactKind.Browser,
            "FeatureCoverageTests", [FeatureLookupQuestions, FeatureChooseQuestions], []),
        new(FeatureChooseQuestions, "Questions", "Exam design", true, FeatureImpactKind.Creation,
            "FeatureCreationTests", [], []),
        new(FeatureIndividualDraw, "Questions", "Exam design", true, FeatureImpactKind.Creation,
            "FeatureCreationTests", [], []),
        new(FeatureRedrawQuestions, "Questions", "Exam design", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [FeatureChangeConfiguration], []),
        new(FeatureCustomWindows, "Questions", "Exam design", true, FeatureImpactKind.Creation,
            "FeatureCreationTests", [], []),
        new(FeatureCustomScoring, "Questions", "Exam design", true, FeatureImpactKind.Creation,
            "FeatureCreationTests", [], []),
        new(FeatureCustomPublication, "Questions", "Exam design", true, FeatureImpactKind.Creation,
            "FeatureCreationTests", [], []),
        new(FeatureChangeConfiguration, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureChangeNotifications, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureMoveAttemptWindow, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureMoveSessionWindow, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureGrantExtraTime, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureRotateLink, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureSoftReset, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureHardReset, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureRevive, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureDeleteTests, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureBulkActions, "Staff", "Exam operations", true, FeatureImpactKind.StaffAction,
            "FeatureActionTests", [], []),
        new(FeatureStaffQuestionReview, "Staff", "Exam operations", true, FeatureImpactKind.Read,
            "FeatureReadTests", [], []),
        new(FeatureStaffLiveUpdates, "Staff", "Exam operations", true, FeatureImpactKind.Read,
            "FeatureSubscriptionTests", [], []),
        new(FeatureAuditBrowser, "Staff", "Security", true, FeatureImpactKind.Read,
            "FeatureReadTests", [], []),
        new(FeatureColumnPreferences, "Staff", "Exam operations", true, FeatureImpactKind.Browser,
            "FeatureCoverageTests", [], []),
        new(FeatureNewAutoInvitations, "Delivery", "Delivery operations", true, FeatureImpactKind.Admission,
            "FeatureDeliveryTests", [], []),
        new(FeatureRequestInvitations, "Delivery", "Delivery operations", true, FeatureImpactKind.Admission,
            "FeatureDeliveryTests", [], []),
        new(FeatureDispatchInvitations, "Delivery", "Delivery operations", true, FeatureImpactKind.Dispatch,
            "FeatureDispatchTests", [], []),
        new(FeatureNewAutoResults, "Delivery", "Delivery operations", true, FeatureImpactKind.Admission,
            "FeatureDeliveryTests", [], []),
        new(FeatureRequestResults, "Delivery", "Delivery operations", true, FeatureImpactKind.Admission,
            "FeatureDeliveryTests", [], []),
        new(FeatureDispatchResults, "Delivery", "Delivery operations", true, FeatureImpactKind.Dispatch,
            "FeatureDispatchTests", [], []),
        new(FeatureNotifyApprovers, "Reporting", "Approval and reporting operations", true, FeatureImpactKind.Admission,
            "FeatureDeliveryTests", [], []),
        new(FeatureDispatchApproverNotices, "Reporting", "Approval and reporting operations", true, FeatureImpactKind.Dispatch,
            "FeatureDispatchTests", [], []),
        new(FeatureNotifyDecisions, "Reporting", "Approval and reporting operations", true, FeatureImpactKind.Admission,
            "FeatureDeliveryTests", [], []),
        new(FeatureDispatchDecisionNotices, "Reporting", "Approval and reporting operations", true, FeatureImpactKind.Dispatch,
            "FeatureDispatchTests", [], []),
        new(FeatureRequestReports, "Reporting", "Approval and reporting operations", true, FeatureImpactKind.Admission,
            "FeatureReportTests", [FeatureDispatchReports], [FeatureReportPdf, FeatureReportExcel]),
        new(FeatureReportPdf, "Reporting", "Approval and reporting operations", true, FeatureImpactKind.Attachment,
            "FeatureReportTests", [], []),
        new(FeatureReportExcel, "Reporting", "Approval and reporting operations", true, FeatureImpactKind.Attachment,
            "FeatureReportTests", [], []),
        new(FeatureDispatchReports, "Reporting", "Approval and reporting operations", true, FeatureImpactKind.Dispatch,
            "FeatureReportTests", [], []),
        new(FeatureTemplates, "Creation", "Exam design", false, FeatureImpactKind.Creation,
            "TemplateAuthorizationTests", [], [FeatureCreateStandalone, FeatureCreateSessions]),
        new(FeatureManageParticipantGroups, "Creation", "Exam operations", false, FeatureImpactKind.StaffAction,
            "ParticipantGroupAuthorizationTests", [], []),
        new(FeatureImportParticipantGroups, "Creation", "Exam operations", false, FeatureImpactKind.Creation,
            "ParticipantGroupAuthorizationTests", [], [FeatureCreateStandalone, FeatureCreateSessions]),
    ];

    private static readonly ImmutableDictionary<SettingId, int> Positions =
        All.Select((item, index) => (item.Id, index)).ToImmutableDictionary(pair => pair.Id, pair => pair.index);

    static FeatureCatalog() => Check(All);

    public static bool IsFeature(SettingId id) => Positions.ContainsKey(id);
    internal static int Position(SettingId id) => Positions.TryGetValue(id, out var index)
        ? index : throw new SettingsValidationException("UNKNOWN");

    public static FeatureDefinition Get(SettingId id) => All[Position(id)];

    public static void Check(IEnumerable<FeatureDefinition> definitions)
    {
        var entries = new Dictionary<SettingId, FeatureDefinition>();
        var actions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var feature in definitions)
        {
            if (!Enum.IsDefined(feature.Id) || !feature.Id.ToString().StartsWith("Feature", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(feature.Owner) || string.IsNullOrWhiteSpace(feature.Group)
                || string.IsNullOrWhiteSpace(feature.Test) || !Enum.IsDefined(feature.Impact)
                || !entries.TryAdd(feature.Id, feature) || !actions.Add(feature.Action))
                throw new SettingsValidationException("FEATURE_CATALOG");
        }

        var visiting = new HashSet<SettingId>();
        var done = new HashSet<SettingId>();
        foreach (var id in entries.Keys)
            Visit(id);

        void Visit(SettingId id)
        {
            if (done.Contains(id)) return;
            if (!entries.TryGetValue(id, out var item) || !visiting.Add(id))
                throw new SettingsValidationException("FEATURE_DEPENDENCY");
            foreach (var required in item.Requires.Concat(item.AnyOf))
                Visit(required);
            visiting.Remove(id);
            done.Add(id);
        }
    }
}
