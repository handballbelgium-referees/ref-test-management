export const Permissions = {
  Superadmin: 'superadmin',
  Privacy: {
    ReviewMailbox: 'privacy:review-mailbox',
  },
  RefTests: {
    Create: 'ref-tests:create',
    ConfigureScoring: 'ref-tests:configure-scoring',
    ConfigurePublication: 'ref-tests:configure-publication',
    PublishResults: 'ref-tests:publish-results',
    CreateExamSession: 'ref-tests:create-exam-session',
    AddExamSessionEntries: 'ref-tests:add-exam-session-entries',
    RetryExamSessionEntries: 'ref-tests:retry-exam-session-entries',
    RescheduleExamSession: 'ref-tests:reschedule-exam-session',
    Reschedule: 'ref-tests:reschedule',
    Delete: 'ref-tests:delete',
    UpdateDetails: 'ref-tests:update-details',
    UpdateConfiguration: 'ref-tests:update-configuration',
    UpdateNotifications: 'ref-tests:update-notifications',
    ExtendTime: 'ref-tests:extend-time',
    RegenerateToken: 'ref-tests:regenerate-token',
    Reset: 'ref-tests:reset',
    Revive: 'ref-tests:revive',
    Approve: 'ref-tests:approve',
    SendInvitations: 'ref-tests:send-invitations',
    SendResults: 'ref-tests:send-results',
    SendReport: 'ref-tests:send-report',
    ViewList: 'ref-tests:view-list',
    ViewExamSessions: 'ref-tests:view-exam-sessions',
    ViewExamSession: 'ref-tests:view-exam-session',
    ViewDetail: 'ref-tests:view-detail',
    ViewDetailQuestions: 'ref-tests:view-detail-questions',
    ViewTitles: 'ref-tests:view-titles',
    All: 'ref-tests:*',
  },
  Questions: {
    Search: 'questions:search',
    View: 'questions:view',
    All: 'questions:*',
  },
  AuditLogs: {
    View: 'audit-logs:view',
    All: 'audit-logs:*',
  },
  Settings: {
    View: 'settings:view',
    Edit: 'settings:edit',
    All: 'settings:*',
  },
  Templates: {
    View: 'templates:view',
    Edit: 'templates:edit',
    All: 'templates:*',
  },
  ParticipantGroups: {
    View: 'participant-groups:view',
    Edit: 'participant-groups:edit',
    All: 'participant-groups:*',
  },
} as const;

const refTests = Permissions.RefTests;
const sessionDetail = [refTests.ViewList, refTests.ViewExamSession] as const;

/** Match route access and visible actions. Confirmation opens the saved session directly. */
export const ExamSessionAccess = {
  directory: [refTests.ViewList, refTests.ViewExamSessions],
  detail: sessionDetail,
  create: [...sessionDetail, refTests.Create, refTests.CreateExamSession],
} as const;
