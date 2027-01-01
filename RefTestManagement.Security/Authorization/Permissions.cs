namespace Handball.Belgium.RefTestManagement.Security;

/// <summary>
/// Task-based permission constants for protected operations and conditional grants.
/// Namespace wildcards and <see cref="Superadmin"/> cover ordinary permissions.
/// <see cref="Privacy.ReviewMailbox"/> always requires its own explicit grant.
/// </summary>
public static class Permissions
{
    /// <summary>Grants ordinary permissions, excluding private mailbox review.</summary>
    public const string Superadmin = "superadmin";

    public static class Privacy
    {
        /// <summary>Reserved for the designated privacy owner or authorized deputy.</summary>
        public const string ReviewMailbox = "privacy:review-mailbox";
    }

    public static class RefTests
    {
        // Mutations
        public const string Create = "ref-tests:create";
        public const string ConfigureScoring = "ref-tests:configure-scoring";
        public const string ConfigurePublication = "ref-tests:configure-publication";
        public const string PublishResults = "ref-tests:publish-results";
        public const string CreateExamSession = "ref-tests:create-exam-session";
        public const string AddExamSessionEntries = "ref-tests:add-exam-session-entries";
        public const string RetryExamSessionEntries = "ref-tests:retry-exam-session-entries";
        public const string Approve = "ref-tests:approve";
        public const string Delete = "ref-tests:delete";
        public const string UpdateDetails = "ref-tests:update-details";
        public const string UpdateConfiguration = "ref-tests:update-configuration";
        public const string UpdateNotifications = "ref-tests:update-notifications";
        public const string ExtendTime = "ref-tests:extend-time";
        public const string RegenerateToken = "ref-tests:regenerate-token";
        public const string Reset = "ref-tests:reset";
        public const string Revive = "ref-tests:revive";
        public const string Reschedule = "ref-tests:reschedule";
        public const string RescheduleExamSession = "ref-tests:reschedule-exam-session";
        public const string SendInvitations = "ref-tests:send-invitations";
        public const string SendResults = "ref-tests:send-results";
        public const string SendReport = "ref-tests:send-report";

        // Queries & subscriptions
        public const string ViewList = "ref-tests:view-list";
        public const string ViewExamSessions = "ref-tests:view-exam-sessions";
        public const string ViewExamSession = "ref-tests:view-exam-session";
        public const string ViewDetail = "ref-tests:view-detail";
        public const string ViewDetailQuestions = "ref-tests:view-detail-questions";
        public const string ViewTitles = "ref-tests:view-titles";

        /// <summary>Wildcard — grants all ref-tests:* permissions.</summary>
        public const string All = "ref-tests:*";
    }

    public static class Questions
    {
        public const string Search = "questions:search";
        public const string View = "questions:view";

        /// <summary>Wildcard — grants all questions:* permissions.</summary>
        public const string All = "questions:*";
    }

    public static class AuditLogs
    {
        public const string View = "audit-logs:view";

        /// <summary>Wildcard — grants all audit-logs:* permissions.</summary>
        public const string All = "audit-logs:*";
    }

    public static class Settings
    {
        public const string View = "settings:view";
        public const string Edit = "settings:edit";

        /// <summary>Wildcard — grants all settings:* permissions.</summary>
        public const string All = "settings:*";
    }

    public static class Templates
    {
        public const string View = "templates:view";
        public const string Edit = "templates:edit";

        /// <summary>Wildcard — grants all templates:* permissions.</summary>
        public const string All = "templates:*";
    }

    /// <summary>Separate grants for reusable contacts, independent of exam and result permissions.</summary>
    public static class ParticipantGroups
    {
        public const string View = "participant-groups:view";
        public const string Edit = "participant-groups:edit";

        /// <summary>Wildcard — grants all participant-groups:* permissions.</summary>
        public const string All = "participant-groups:*";
    }

    /// <summary>
    /// All individual (non-wildcard) permissions. Used to register authorization policies.
    /// </summary>
    public static readonly IReadOnlyList<string> All =
    [
        RefTests.Create,
        RefTests.ConfigureScoring,
        RefTests.ConfigurePublication,
        RefTests.PublishResults,
        RefTests.CreateExamSession,
        RefTests.AddExamSessionEntries,
        RefTests.RetryExamSessionEntries,
        RefTests.Approve,
        RefTests.Delete,
        RefTests.UpdateDetails,
        RefTests.UpdateConfiguration,
        RefTests.UpdateNotifications,
        RefTests.ExtendTime,
        RefTests.RegenerateToken,
        RefTests.Reset,
        RefTests.Revive,
        RefTests.Reschedule,
        RefTests.RescheduleExamSession,
        RefTests.SendInvitations,
        RefTests.SendResults,
        RefTests.SendReport,
        RefTests.ViewList,
        RefTests.ViewExamSessions,
        RefTests.ViewExamSession,
        RefTests.ViewDetail,
        RefTests.ViewDetailQuestions,
        RefTests.ViewTitles,
        Questions.Search,
        Questions.View,
        AuditLogs.View,
        Settings.View,
        Settings.Edit,
        Templates.View,
        Templates.Edit,
        ParticipantGroups.View,
        ParticipantGroups.Edit,
        Privacy.ReviewMailbox,
    ];
}
