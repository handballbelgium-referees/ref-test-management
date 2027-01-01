namespace Handball.Belgium.RefTestManagement.Application.Settings;

public enum SettingId
{
    EnabledLanguages, PassingPercentage, InCorrect, NotAnswered, NegativeScore, PenalizeGuessingStrategy,
    ExpirationIfNotStarted, ScheduledDelayMinutes, PollingIntervalSeconds, BatchSize,
    StandaloneScore, StandaloneReview, SessionScore, SessionReview,
    // Stored names are part of format 1. Append new identifiers, never reuse them.
    FeatureCreateStandalone,
    FeatureCreateBatch,
    FeatureCreateSessions,
    FeatureAddSessionEntries,
    FeatureSubmitForApproval,
    FeaturePasteParticipants,
    FeatureSuggestTitles,
    FeatureSearchQuestions,
    FeatureLookupQuestions,
    FeaturePasteQuestions,
    FeatureChooseQuestions,
    FeatureIndividualDraw,
    FeatureRedrawQuestions,
    FeatureCustomWindows,
    FeatureCustomScoring,
    FeatureCustomPublication,
    FeatureChangeConfiguration,
    FeatureChangeNotifications,
    FeatureMoveAttemptWindow,
    FeatureMoveSessionWindow,
    FeatureGrantExtraTime,
    FeatureRotateLink,
    FeatureSoftReset,
    FeatureHardReset,
    FeatureRevive,
    FeatureDeleteTests,
    FeatureBulkActions,
    FeatureStaffQuestionReview,
    FeatureStaffLiveUpdates,
    FeatureAuditBrowser,
    FeatureColumnPreferences,
    FeatureNewAutoInvitations,
    FeatureRequestInvitations,
    FeatureDispatchInvitations,
    FeatureNewAutoResults,
    FeatureRequestResults,
    FeatureDispatchResults,
    FeatureNotifyApprovers,
    FeatureDispatchApproverNotices,
    FeatureNotifyDecisions,
    FeatureDispatchDecisionNotices,
    FeatureRequestReports,
    FeatureReportPdf,
    FeatureReportExcel,
    FeatureDispatchReports,
    FeatureTemplates,
    FeatureManageParticipantGroups,
    FeatureImportParticipantGroups,
}

public enum SettingAccess { Live, Restart, Fixed, Deploy, Status, Secret, Impact }
public enum SettingSource { Code, File, Environment, CommandLine, Deployment, Mixed, Saved, Locked }
public enum SettingKind { ReadOnly, Number, Boolean, Languages, Publication }
public enum SettingConsumer { Api, Worker, Both }

/// <summary>Only entries with a closed ID can be changed. Key is also the stable localization identifier.</summary>
public sealed record SettingDefinition(string Key, string Group, SettingAccess Access, SettingConsumer Consumer,
    SettingId? Id = null, SettingKind Kind = SettingKind.ReadOnly, int? Minimum = null, int? Maximum = null,
    string? Unit = null);
