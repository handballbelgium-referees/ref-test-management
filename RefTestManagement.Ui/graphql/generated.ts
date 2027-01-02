import { gql } from 'apollo-angular';
import { Injectable } from '@angular/core';
import * as Apollo from 'apollo-angular';
/** Internal type. DO NOT USE DIRECTLY. */
type Exact<T extends { [key: string]: unknown }> = { [K in keyof T]: T[K] };
/** Internal type. DO NOT USE DIRECTLY. */
export type Incremental<T> = T | { [P in keyof T]?: P extends ' $fragmentName' | '__typename' ? T[P] : never };
export type AcceptPrivacyNoticeInput = {
  acknowledgeOnly?: boolean;
  expectedAttemptId?: string | number | null | undefined;
  noticeLanguage?: string | null | undefined;
  noticeOfferRevision?: string | null | undefined;
  noticeRevision?: string | null | undefined;
  noticeVersion: string;
  token: string;
};

export type AddExamSessionEntriesInput = {
  expectedVersion: number;
  requestId: string;
  rows: Array<ExamSessionRowInput>;
  sessionId: string;
};

export type AddParticipantGroupMemberInput = {
  confirmDistinct: boolean;
  email: string;
  expectedVersion: string;
  firstName: string;
  groupId: string;
  lastName: string;
  storageAuthorized: boolean;
};

export type ApplicationSettingChangeInput = {
  flag?: boolean | null | undefined;
  id: SettingId;
  languages?: Array<string> | null | undefined;
  mode?: PublicationMode | null | undefined;
  number?: number | null | undefined;
  operation: SettingOperation;
};

export type ApplyApplicationSettingsInput = {
  changes: Array<ApplicationSettingChangeInput>;
  confirmation: string;
  revision: string;
};

export type ApplyMailboxReviewInput = {
  action: MailboxReviewAction;
  ambiguityResolved: boolean;
  confirmation: string;
  email: string;
  privatelyRecorded: boolean;
};

export type ApproveRefTestsInput = {
  ids: Array<string | number>;
};

export type AuditLogDtoFilterInput = {
  actorEmail?: StringOperationFilterInput | null | undefined;
  actorName?: StringOperationFilterInput | null | undefined;
  and?: Array<AuditLogDtoFilterInput> | null | undefined;
  data?: StringOperationFilterInput | null | undefined;
  headers?: StringOperationFilterInput | null | undefined;
  id?: UuidOperationFilterInput | null | undefined;
  isArchived?: BooleanOperationFilterInput | null | undefined;
  or?: Array<AuditLogDtoFilterInput> | null | undefined;
  seqId?: LongOperationFilterInput | null | undefined;
  streamId?: StringOperationFilterInput | null | undefined;
  timestamp?: DateTimeOperationFilterInput | null | undefined;
  type?: StringOperationFilterInput | null | undefined;
  version?: LongOperationFilterInput | null | undefined;
};

export type AuditLogDtoSortInput = {
  actorEmail?: SortEnumType | null | undefined;
  actorName?: SortEnumType | null | undefined;
  data?: SortEnumType | null | undefined;
  headers?: SortEnumType | null | undefined;
  id?: SortEnumType | null | undefined;
  isArchived?: SortEnumType | null | undefined;
  seqId?: SortEnumType | null | undefined;
  streamId?: SortEnumType | null | undefined;
  timestamp?: SortEnumType | null | undefined;
  type?: SortEnumType | null | undefined;
  version?: SortEnumType | null | undefined;
};

export type BooleanOperationFilterInput = {
  eq?: boolean | null | undefined;
  neq?: boolean | null | undefined;
};

export type CompleteRefTestInput = {
  language?: string | null | undefined;
  selectedAnswerIds: Array<string>;
  token: string;
};

export type ConfirmPersonalDataExportInput = {
  key: string;
};

export type ConfirmPrivacyWithdrawalInput = {
  key: string;
};

export type CorrectParticipantGroupMemberInput = {
  confirmDistinct: boolean;
  email: string;
  expectedMemberVersion: string;
  expectedVersion: string;
  firstName: string;
  groupId: string;
  lastName: string;
  memberId: string;
  storageAuthorized: boolean;
};

export type CreateExamSessionInput = {
  expectedCreationMarker?: string | null | undefined;
  expectedPublicationDefaults?: ExpectedPublicationDefaultsInput | null | undefined;
  expectedScoringDefaults?: ExpectedScoringDefaultsInput | null | undefined;
  groupRoster?: GroupRosterInput | null | undefined;
  maxTimeInMinutes: number;
  name: string;
  numberOfQuestions: number;
  publicationOverride?: RefTestPublicationInput | null | undefined;
  requestId: string;
  rows: Array<ExamSessionRowInput>;
  schedule?: RefTestScheduleInput | null | undefined;
  scheduledAt?: string | null | undefined;
  scoringOverride?: RefTestScoringInput | null | undefined;
  selection: ExamQuestionSelection;
  sendAutomatedInvitations?: boolean;
  sendAutomatedResults?: boolean;
  specificQuestionNumbers?: Array<string> | null | undefined;
  title: TitleInput;
};

export type CreateParticipantGroupInput = {
  name: string;
};

export type CreateRefTestSessionInput = {
  token: string;
};

export type CreateRefTestTemplateInput = {
  configuration: RefTestTemplateConfigurationInput;
  expectedCreationMarker: string;
  inSession: boolean;
  name: string;
};

export type CreateRefTestsInput = {
  expectedCreationMarker?: string | null | undefined;
  expectedPublicationDefaults?: ExpectedPublicationDefaultsInput | null | undefined;
  expectedScoringDefaults?: ExpectedScoringDefaultsInput | null | undefined;
  groupRoster?: GroupRosterInput | null | undefined;
  maxTimeInMinutes: number;
  numberOfQuestions: number;
  publicationOverride?: RefTestPublicationInput | null | undefined;
  randomQuestionsForEachUser: boolean;
  schedule?: RefTestScheduleInput | null | undefined;
  scheduledAt?: string | null | undefined;
  scoringOverride?: RefTestScoringInput | null | undefined;
  sendAutomatedInvitations?: boolean;
  sendAutomatedResults?: boolean;
  specificQuestionNumbers?: Array<string> | null | undefined;
  title: TitleInput;
  users: Array<UserInput>;
};

export type DateTimeOperationFilterInput = {
  eq?: string | null | undefined;
  gt?: string | null | undefined;
  gte?: string | null | undefined;
  in?: Array<string | null | undefined> | null | undefined;
  lt?: string | null | undefined;
  lte?: string | null | undefined;
  neq?: string | null | undefined;
  ngt?: string | null | undefined;
  ngte?: string | null | undefined;
  nin?: Array<string | null | undefined> | null | undefined;
  nlt?: string | null | undefined;
  nlte?: string | null | undefined;
};

export type DeleteRefTestsInput = {
  ids: Array<string | number>;
};

export type ExamEntryFailure =
  | 'APPROVAL_NOTIFICATION'
  | 'BUILD'
  | 'INVITATION';

export type ExamQuestionSelection =
  | 'FIXED'
  | 'RANDOM_PER_PARTICIPANT'
  | 'SHARED_RANDOM';

export type ExamSessionRetryRowInput = {
  email: string;
  entryId: string;
  expectedVersion: number;
  firstName: string;
  lastName: string;
};

export type ExamSessionRowInput = {
  email: string;
  firstName: string;
  lastName: string;
  rowKey: string;
};

export type ExistingExamEffect =
  | 'KEEP_ACCESS'
  | 'KEEP_APPROVALS'
  | 'KEEP_COMMITMENTS'
  | 'KEEP_POLICIES'
  | 'KEEP_RELEASES';

export type ExpectedPublicationDefaultsInput = {
  review: PublicationMode;
  revision: number;
  score: PublicationMode;
};

export type ExpectedScoringDefaultsInput = {
  correct: number;
  inCorrect: number;
  negativeScore: boolean;
  notAnswered: number;
  passingPercentage: number;
  penalizeGuessingStrategy: boolean;
};

export type ExtendRefTestTimeInput = {
  additionalMinutes: number;
  id: string | number;
};

export type FeatureImpactKind =
  | 'ADMISSION'
  | 'ATTACHMENT'
  | 'BROWSER'
  | 'CREATION'
  | 'DISPATCH'
  | 'READ'
  | 'STAFF_ACTION';

export type FloatOperationFilterInput = {
  eq?: number | null | undefined;
  gt?: number | null | undefined;
  gte?: number | null | undefined;
  in?: Array<number | null | undefined> | null | undefined;
  lt?: number | null | undefined;
  lte?: number | null | undefined;
  neq?: number | null | undefined;
  ngt?: number | null | undefined;
  ngte?: number | null | undefined;
  nin?: Array<number | null | undefined> | null | undefined;
  nlt?: number | null | undefined;
  nlte?: number | null | undefined;
};

export type GroupRosterBindingInput = {
  expectedMemberVersion: string;
  expectedVersion: string;
  groupId: string;
  inputIndex?: number | null | undefined;
  memberId: string;
  rowKey?: string | null | undefined;
};

export type GroupRosterInput = {
  bindings: Array<GroupRosterBindingInput>;
  resolutions?: Array<RosterResolutionInput> | null | undefined;
};

export type IntOperationFilterInput = {
  eq?: number | null | undefined;
  gt?: number | null | undefined;
  gte?: number | null | undefined;
  in?: Array<number | null | undefined> | null | undefined;
  lt?: number | null | undefined;
  lte?: number | null | undefined;
  neq?: number | null | undefined;
  ngt?: number | null | undefined;
  ngte?: number | null | undefined;
  nin?: Array<number | null | undefined> | null | undefined;
  nlt?: number | null | undefined;
  nlte?: number | null | undefined;
};

export type InvitationMode =
  | 'AS_SOON_AS_ELIGIBLE'
  | 'AT_OPENING'
  | 'DISABLED'
  | 'SCHEDULED';

export type LongOperationFilterInput = {
  eq?: number | null | undefined;
  gt?: number | null | undefined;
  gte?: number | null | undefined;
  in?: Array<number | null | undefined> | null | undefined;
  lt?: number | null | undefined;
  lte?: number | null | undefined;
  neq?: number | null | undefined;
  ngt?: number | null | undefined;
  ngte?: number | null | undefined;
  nin?: Array<number | null | undefined> | null | undefined;
  nlt?: number | null | undefined;
  nlte?: number | null | undefined;
};

export type MailboxInterruptionKind =
  | 'EXPORT'
  | 'WITHDRAWAL';

export type MailboxReviewAction =
  | 'ACKNOWLEDGE'
  | 'CLEAR'
  | 'RECORD_DISPUTE'
  | 'RETAIN';

export type ParticipantAvailability =
  | 'CLOSED'
  | 'COMPLETED'
  | 'READY'
  | 'RUNNING'
  | 'WAITING';

export type ParticipantGroupPurpose =
  | 'MAINTENANCE'
  | 'SESSION'
  | 'STANDALONE';

export type ParticipantResultAvailability =
  | 'PENDING'
  | 'RELEASED'
  | 'UNAVAILABLE';

export type PersonalDataExportRequestInput = {
  email: string;
};

export type PreviewApplicationSettingsInput = {
  changes: Array<ApplicationSettingChangeInput>;
  revision: string;
};

export type PreviewMailboxReviewInput = {
  action: MailboxReviewAction;
  email: string;
};

export type PrivacyWithdrawalRequestInput = {
  email: string;
};

export type PublicationBlock =
  | 'ALREADY_RELEASED'
  | 'AWAITING_CLOSE'
  | 'AWAITING_SCORE'
  | 'AWAITING_STAFF'
  | 'INACTIVE'
  | 'INCOMPLETE'
  | 'INVALID_STATE'
  | 'NONE'
  | 'NOT_MANUAL';

export type PublicationContent =
  | 'FULL_REVIEW'
  | 'NONE'
  | 'SCORE';

export type PublicationMode =
  | 'IMMEDIATE'
  | 'MANUAL'
  | 'SESSION_CLOSE';

export type PublicationOrigin =
  | 'DEFAULT'
  | 'OVERRIDE'
  | 'UPGRADE';

export type PublicationTrigger =
  | 'ADOPTION'
  | 'COMPLETION'
  | 'MANUAL'
  | 'SESSION_CLOSE';

export type PublishExamSessionResultsInput = {
  action: ReleaseAction;
  fingerprint: string;
  id: string;
  requestId: string;
};

export type PublishRefTestResultsInput = {
  action: ReleaseAction;
  fingerprint: string;
  id: string | number;
  requestId: string;
};

export type QueueEffect =
  | 'HOLD_AND_REVALIDATE'
  | 'KEEP_QUEUED'
  | 'RECHECK_FORMATS'
  | 'REQUIRE_NEW_REPORT'
  | 'UNCHANGED';

export type RecipientCorrectionOutcome =
  | 'AWAITING_APPROVAL'
  | 'CARRIED'
  | 'INELIGIBLE'
  | 'RECONCILIATION'
  | 'REQUESTED'
  | 'REVOKED'
  | 'UNCHANGED';

/** Filter RefTests based on Id, Email or Status */
export type RefTestFilterInput = {
  and?: Array<RefTestFilterInput> | null | undefined;
  /** Filter on answer score of the RefTest */
  answerScore?: IntOperationFilterInput | null | undefined;
  /** Filter on total possible answer score */
  answerTotal?: IntOperationFilterInput | null | undefined;
  /** Filter on completion date of the RefTest */
  completedAt?: DateTimeOperationFilterInput | null | undefined;
  /** Filter on creation date of the RefTest */
  createdAt?: DateTimeOperationFilterInput | null | undefined;
  /** Filter on email of the user who started the RefTest */
  email?: StringOperationFilterInput | null | undefined;
  /** Filter on first name of the user who started the RefTest */
  firstName?: StringOperationFilterInput | null | undefined;
  /** Filter on invitation was sent for the RefTest */
  invitationSent?: BooleanOperationFilterInput | null | undefined;
  /** Filter on whether the RefTest has been anonymized (privacy erasure/consent withdrawal) */
  isAnonymized?: BooleanOperationFilterInput | null | undefined;
  /** Filter on language where the RefTest was taken */
  language?: StringOperationFilterInput | null | undefined;
  /** Filter on last name of the user who started the RefTest */
  lastName?: StringOperationFilterInput | null | undefined;
  /** Filter on maximum time in minutes for the RefTest */
  maxTimeInMinutes?: IntOperationFilterInput | null | undefined;
  /** Filter on name of the user who started the RefTest (e.g., ) */
  name?: StringOperationFilterInput | null | undefined;
  /** Filter on number of questions in the RefTest */
  numberOfQuestions?: IntOperationFilterInput | null | undefined;
  or?: Array<RefTestFilterInput> | null | undefined;
  /** Filter on percentage of correct answers */
  percentage?: FloatOperationFilterInput | null | undefined;
  /** Filter on question score of the RefTest */
  questionScore?: IntOperationFilterInput | null | undefined;
  /** Filter on total possible question score */
  questionTotal?: IntOperationFilterInput | null | undefined;
  /** Filter on results were sent for the RefTest */
  resultsSent?: BooleanOperationFilterInput | null | undefined;
  /** Filter on scheduled date of the RefTest */
  scheduledAt?: DateTimeOperationFilterInput | null | undefined;
  /** Filter on whether invitations are sent automatically */
  sendInvitationsAutomatically?: BooleanOperationFilterInput | null | undefined;
  /** Filter on whether results are sent automatically */
  sendResultsAutomatically?: BooleanOperationFilterInput | null | undefined;
  /** Filter on start date of the RefTest */
  startedAt?: DateTimeOperationFilterInput | null | undefined;
  /** Filter on status of the RefTest (e.g., InProgress, Completed, Expired) */
  status?: RefTestStatusOperationFilterInput | null | undefined;
  /** Filter on RefTest title */
  title?: RefTestTitleFilterInput | null | undefined;
};

export type RefTestPublicationInput = {
  review: PublicationMode;
  score: PublicationMode;
};

export type RefTestResetType =
  | 'HARD'
  | 'SOFT';

export type RefTestScheduleInput = {
  invitationAt?: string | null | undefined;
  mode: InvitationMode;
  opensAt?: string | null | undefined;
  startBefore?: string | null | undefined;
  timeZoneId: string;
  validity?: string | null | undefined;
};

export type RefTestScoringInput = {
  inCorrect: number;
  negativeScore: boolean;
  notAnswered: number;
  passingPercentage: number;
  penalizeGuessingStrategy: boolean;
};

export type RefTestSessionStatus =
  | 'ACQUIRED'
  | 'BLOCKED';

/** Sort RefTests by Id, Email, Status, Creation Date, Start Date, Completion Date, Percentage, QuestionScore, Number of Questions and Maximum Time */
export type RefTestSortInput = {
  /** Sort on answer score of the RefTest */
  answerScore?: SortEnumType | null | undefined;
  /** Sort on total possible answer score */
  answerTotal?: SortEnumType | null | undefined;
  /** Sort on completion date of the RefTest */
  completedAt?: SortEnumType | null | undefined;
  /** Sort on creation date of the RefTest */
  createdAt?: SortEnumType | null | undefined;
  /** Sort on email of the user who started the RefTest */
  email?: SortEnumType | null | undefined;
  /** Sort on first name of the user who started the RefTest */
  firstName?: SortEnumType | null | undefined;
  /** Sort on invitation was sent for the RefTest */
  invitationSent?: SortEnumType | null | undefined;
  /** Sort on language where the RefTest was taken */
  language?: SortEnumType | null | undefined;
  /** Sort on last name of the user who started the RefTest */
  lastName?: SortEnumType | null | undefined;
  /** Sort on maximum time in minutes for the RefTest */
  maxTimeInMinutes?: SortEnumType | null | undefined;
  /** Sort on name of the user who started the RefTest (e.g., ) */
  name?: SortEnumType | null | undefined;
  /** Sort on number of questions in the RefTest */
  numberOfQuestions?: SortEnumType | null | undefined;
  /** Sort on percentage of correct answers */
  percentage?: SortEnumType | null | undefined;
  /** Sort on question score of the RefTest */
  questionScore?: SortEnumType | null | undefined;
  /** Sort on total possible question score */
  questionTotal?: SortEnumType | null | undefined;
  /** Sort on results were sent for the RefTest */
  resultsSent?: SortEnumType | null | undefined;
  /** Sort on scheduled date of the RefTest */
  scheduledAt?: SortEnumType | null | undefined;
  /** Sort on whether invitations are sent automatically */
  sendInvitationsAutomatically?: SortEnumType | null | undefined;
  /** Sort on whether results are sent automatically */
  sendResultsAutomatically?: SortEnumType | null | undefined;
  /** Sort on start date of the RefTest */
  startedAt?: SortEnumType | null | undefined;
  /** Sort on status of the RefTest (e.g., InProgress, Completed, Expired) */
  status?: SortEnumType | null | undefined;
};

export type RefTestStatus =
  | 'COMPLETED'
  | 'EXPIRED'
  | 'IN_PROGRESS'
  | 'PENDING'
  | 'PENDING_APPROVAL'
  | 'REJECTED';

export type RefTestStatusOperationFilterInput = {
  eq?: RefTestStatus | null | undefined;
  in?: Array<RefTestStatus> | null | undefined;
  neq?: RefTestStatus | null | undefined;
  nin?: Array<RefTestStatus> | null | undefined;
};

export type RefTestTemplateConfigurationInput = {
  invitationMode: InvitationMode;
  maxTimeInMinutes: number;
  numberOfQuestions: number;
  publicationOverride?: RefTestPublicationInput | null | undefined;
  scoringOverride?: RefTestScoringInput | null | undefined;
  selection: ExamQuestionSelection;
  sendAutomatedResults: boolean;
  specificQuestionNumbers?: Array<string> | null | undefined;
};

/** Filter RefTest titles based on Value */
export type RefTestTitleFilterInput = {
  and?: Array<RefTestTitleFilterInput> | null | undefined;
  or?: Array<RefTestTitleFilterInput> | null | undefined;
  /** Filter on RefTest title value */
  value?: StringOperationFilterInput | null | undefined;
};

/** Sort RefTest titles by Value */
export type RefTestTitleSortInput = {
  /** Sort on RefTest title value */
  value?: SortEnumType | null | undefined;
};

export type RegenerateRefTestTokenInput = {
  refTestId: string | number;
};

export type RejectRefTestsInput = {
  ids: Array<string | number>;
  reason: string;
};

export type ReleaseAction =
  | 'BOTH'
  | 'REVIEW'
  | 'SCORE';

export type RemoveParticipantGroupMemberInput = {
  expectedMemberVersion: string;
  expectedVersion: string;
  groupId: string;
  memberId: string;
};

export type RenameParticipantGroupInput = {
  expectedVersion: string;
  groupId: string;
  name: string;
};

export type RenewParticipantGroupMemberInput = {
  expectedMemberVersion: string;
  expectedVersion: string;
  groupId: string;
  memberId: string;
  storageAuthorized: boolean;
};

export type RequestPersonalDataExportInput = {
  input: PersonalDataExportRequestInput;
};

export type RequestPrivacyWithdrawalInput = {
  input: PrivacyWithdrawalRequestInput;
};

export type RescheduleExamSessionInput = {
  acknowledgeReopening?: boolean;
  expectedVersion: number;
  id: string;
  previewFingerprint?: string | null | undefined;
  schedule: RefTestScheduleInput;
};

export type RescheduleRefTestInput = {
  acknowledgeReopening?: boolean;
  expectedVersion: number;
  id: string | number;
  previewFingerprint?: string | null | undefined;
  schedule: RefTestScheduleInput;
};

export type ResetRefTestsInput = {
  acknowledgeReopening?: boolean;
  expectedVersion?: number | null | undefined;
  ids: Array<string | number>;
  regenerateToken: boolean;
  reopeningFingerprint?: string | null | undefined;
  replacementSchedule?: RefTestScheduleInput | null | undefined;
  resetType: RefTestResetType;
};

export type RetireParticipantGroupInput = {
  expectedVersion: string;
  groupId: string;
};

export type RetireRefTestTemplateInput = {
  expectedVersion: string;
  id: string;
  inSession: boolean;
};

export type RetryExamSessionEntriesInput = {
  requestId: string;
  rows: Array<ExamSessionRetryRowInput>;
  sessionId: string;
};

export type ReviewedRosterRowInput = {
  email: string;
  firstName: string;
  inputIndex?: number | null | undefined;
  lastName: string;
  rowKey?: string | null | undefined;
};

export type ReviveRefTestsInput = {
  acknowledgeReopening?: boolean;
  expectedVersion?: number | null | undefined;
  ids: Array<string | number>;
  reopeningFingerprint?: string | null | undefined;
  replacementSchedule?: RefTestScheduleInput | null | undefined;
};

export type RosterResolutionInput = {
  code: string;
  rows: Array<ReviewedRosterRowInput>;
};

export type SaveRefTestProgressInput = {
  currentQuestionIndex: number;
  language: string;
  selectedAnswerIds: Array<string>;
  token: string;
};

export type ScoringOrigin =
  | 'DEPLOYMENT'
  | 'OVERRIDE'
  | 'UPGRADE';

export type ScoringOutcome =
  | 'FAILED'
  | 'PASSED'
  | 'POLICY_UNKNOWN'
  | 'UNGRADED';

export type SendInvitationsInput = {
  ids: Array<string | number>;
};

export type SendReportInput = {
  expectedFormats?: Array<string> | null | undefined;
  ids: Array<string | number>;
};

export type SendResultsInput = {
  ids: Array<string | number>;
  requestId?: string | null | undefined;
};

export type SettingAccess =
  | 'DEPLOY'
  | 'FIXED'
  | 'IMPACT'
  | 'LIVE'
  | 'RESTART'
  | 'SECRET'
  | 'STATUS';

export type SettingConsumer =
  | 'API'
  | 'BOTH'
  | 'WORKER';

export type SettingId =
  | 'BATCH_SIZE'
  | 'ENABLED_LANGUAGES'
  | 'EXPIRATION_IF_NOT_STARTED'
  | 'FEATURE_ADD_SESSION_ENTRIES'
  | 'FEATURE_AUDIT_BROWSER'
  | 'FEATURE_BULK_ACTIONS'
  | 'FEATURE_CHANGE_CONFIGURATION'
  | 'FEATURE_CHANGE_NOTIFICATIONS'
  | 'FEATURE_CHOOSE_QUESTIONS'
  | 'FEATURE_COLUMN_PREFERENCES'
  | 'FEATURE_CREATE_BATCH'
  | 'FEATURE_CREATE_SESSIONS'
  | 'FEATURE_CREATE_STANDALONE'
  | 'FEATURE_CUSTOM_PUBLICATION'
  | 'FEATURE_CUSTOM_SCORING'
  | 'FEATURE_CUSTOM_WINDOWS'
  | 'FEATURE_DELETE_TESTS'
  | 'FEATURE_DISPATCH_APPROVER_NOTICES'
  | 'FEATURE_DISPATCH_DECISION_NOTICES'
  | 'FEATURE_DISPATCH_INVITATIONS'
  | 'FEATURE_DISPATCH_REPORTS'
  | 'FEATURE_DISPATCH_RESULTS'
  | 'FEATURE_GRANT_EXTRA_TIME'
  | 'FEATURE_HARD_RESET'
  | 'FEATURE_IMPORT_PARTICIPANT_GROUPS'
  | 'FEATURE_INDIVIDUAL_DRAW'
  | 'FEATURE_LOOKUP_QUESTIONS'
  | 'FEATURE_MANAGE_PARTICIPANT_GROUPS'
  | 'FEATURE_MOVE_ATTEMPT_WINDOW'
  | 'FEATURE_MOVE_SESSION_WINDOW'
  | 'FEATURE_NEW_AUTO_INVITATIONS'
  | 'FEATURE_NEW_AUTO_RESULTS'
  | 'FEATURE_NOTIFY_APPROVERS'
  | 'FEATURE_NOTIFY_DECISIONS'
  | 'FEATURE_PASTE_PARTICIPANTS'
  | 'FEATURE_PASTE_QUESTIONS'
  | 'FEATURE_REDRAW_QUESTIONS'
  | 'FEATURE_REPORT_EXCEL'
  | 'FEATURE_REPORT_PDF'
  | 'FEATURE_REQUEST_INVITATIONS'
  | 'FEATURE_REQUEST_REPORTS'
  | 'FEATURE_REQUEST_RESULTS'
  | 'FEATURE_REVIVE'
  | 'FEATURE_ROTATE_LINK'
  | 'FEATURE_SEARCH_QUESTIONS'
  | 'FEATURE_SOFT_RESET'
  | 'FEATURE_STAFF_LIVE_UPDATES'
  | 'FEATURE_STAFF_QUESTION_REVIEW'
  | 'FEATURE_SUBMIT_FOR_APPROVAL'
  | 'FEATURE_SUGGEST_TITLES'
  | 'FEATURE_TEMPLATES'
  | 'IN_CORRECT'
  | 'NEGATIVE_SCORE'
  | 'NOT_ANSWERED'
  | 'PASSING_PERCENTAGE'
  | 'PENALIZE_GUESSING_STRATEGY'
  | 'POLLING_INTERVAL_SECONDS'
  | 'SCHEDULED_DELAY_MINUTES'
  | 'SESSION_REVIEW'
  | 'SESSION_SCORE'
  | 'STANDALONE_REVIEW'
  | 'STANDALONE_SCORE';

export type SettingImpact =
  | 'EXTERNAL'
  | 'FEATURE'
  | 'NEW_DELIVERIES'
  | 'NEW_EXAMS'
  | 'NEXT_LOAD'
  | 'RESTART';

export type SettingKind =
  | 'BOOLEAN'
  | 'LANGUAGES'
  | 'NUMBER'
  | 'PUBLICATION'
  | 'READ_ONLY';

export type SettingOperation =
  | 'RESET'
  | 'SET';

export type SettingSource =
  | 'CODE'
  | 'COMMAND_LINE'
  | 'DEPLOYMENT'
  | 'ENVIRONMENT'
  | 'FILE'
  | 'LOCKED'
  | 'MIXED'
  | 'SAVED';

export type SortEnumType =
  | 'ASC'
  | 'DESC';

export type StaffPublicationBlock =
  | 'AWAITING_CLOSE'
  | 'AWAITING_PROCESSING'
  | 'AWAITING_SCORE'
  | 'AWAITING_STAFF'
  | 'AWAITING_START_DEADLINES'
  | 'AWAITING_SUBMISSIONS'
  | 'INCOMPLETE'
  | 'INVALID_STATE';

export type StartRefTestInput = {
  noticeReceiptId?: string | null | undefined;
  token: string;
};

export type StringOperationFilterInput = {
  and?: Array<StringOperationFilterInput> | null | undefined;
  contains?: string | null | undefined;
  endsWith?: string | null | undefined;
  eq?: string | null | undefined;
  in?: Array<string | null | undefined> | null | undefined;
  ncontains?: string | null | undefined;
  nendsWith?: string | null | undefined;
  neq?: string | null | undefined;
  nin?: Array<string | null | undefined> | null | undefined;
  nstartsWith?: string | null | undefined;
  or?: Array<StringOperationFilterInput> | null | undefined;
  startsWith?: string | null | undefined;
};

export type TitleInput = {
  id?: string | number | null | undefined;
  name?: string | null | undefined;
};

export type UpdateRefTestConfigurationInput = {
  id: string | number;
  maxTimeInMinutes: number;
  numberOfQuestions: number;
  randomQuestions?: boolean;
  specificQuestionNumbers?: Array<string> | null | undefined;
  title: TitleInput;
};

export type UpdateRefTestDetailsInput = {
  confirmSameParticipant?: boolean;
  email: string;
  expectedVersion?: number | null | undefined;
  firstName: string;
  id: string | number;
  lastName: string;
  resendInvitation?: boolean;
};

export type UpdateRefTestNotificationSettingsInput = {
  id: string | number;
  sendInvitationsAutomatically?: boolean | null | undefined;
  sendResultsAutomatically?: boolean | null | undefined;
};

export type UpdateRefTestTemplateInput = {
  configuration: RefTestTemplateConfigurationInput;
  expectedCreationMarker: string;
  expectedVersion: string;
  id: string;
  inSession: boolean;
  name: string;
};

export type UserInput = {
  email: string;
  firstName: string;
  lastName: string;
};

export type UuidOperationFilterInput = {
  eq?: string | null | undefined;
  gt?: string | null | undefined;
  gte?: string | null | undefined;
  in?: Array<string | null | undefined> | null | undefined;
  lt?: string | null | undefined;
  lte?: string | null | undefined;
  neq?: string | null | undefined;
  ngt?: string | null | undefined;
  ngte?: string | null | undefined;
  nin?: Array<string | null | undefined> | null | undefined;
  nlt?: string | null | undefined;
  nlte?: string | null | undefined;
};

export type WithdrawConsentInput = {
  token: string;
};

export type GetAuditLogsQueryVariables = Exact<{
  first?: number | null | undefined;
  after?: string | null | undefined;
  where?: AuditLogDtoFilterInput | null | undefined;
  order?: Array<AuditLogDtoSortInput> | AuditLogDtoSortInput | null | undefined;
}>;


export type GetAuditLogsQuery = { auditLogs: { totalCount: number, edges: Array<{ cursor: string, node: { seqId: number, id: string, streamId: string, version: number, data: string | null, type: string, timestamp: string, actorName: string, actorEmail: string, headers: string | null, nodeId: string | null } }> | null, pageInfo: { hasNextPage: boolean, endCursor: string | null } } | null };

export type AddExamSessionEntriesMutationVariables = Exact<{
  input: AddExamSessionEntriesInput;
}>;


export type AddExamSessionEntriesMutation = { addExamSessionEntries: { examSessionReceipt: { sessionId: string, version: number, accepted: number, failed: number, replayed: boolean, rows: Array<{ rowKey: string, entryId: string, failure: ExamEntryFailure | null }> } | null } };

export type SubmissionReceiptFragment = { sessionId: string, version: number, accepted: number, failed: number, replayed: boolean, rows: Array<{ rowKey: string, entryId: string, failure: ExamEntryFailure | null }> };

export type CreateExamSessionMutationVariables = Exact<{
  input: CreateExamSessionInput;
}>;


export type CreateExamSessionMutation = { createExamSession: { examSessionReceipt: { sessionId: string, version: number, accepted: number, failed: number, replayed: boolean, rows: Array<{ rowKey: string, entryId: string, failure: ExamEntryFailure | null }> } | null } };

export type SessionOverviewFragment = { id: string, name: string, title: string, createdAtUtc: string, rosterLockedAtUtc: string | null, version: number, canReschedule?: boolean, settings: { numberOfQuestions: number, maxTimeInMinutes: number, selection: ExamQuestionSelection, scheduledAt: string | null, sendAutomatedInvitations: boolean, sendAutomatedResults: boolean, schedule: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null }, scoringPolicy: { passingPercentage: number, correct: number, inCorrect: number, notAnswered: number, negativeScore: boolean, penalizeGuessingStrategy: boolean, origin: ScoringOrigin, frozenAtUtc: string, version: number } | null } };

export type SessionHeaderFragment = { id: string, name: string, title: string, createdAtUtc: string, rosterLockedAtUtc: string | null, version: number, canReschedule?: boolean, publication?: { cycle: number, closedAtUtc: string | null, nextCheckUtc: string | null, latestStartBeforeUtc: string, answerKeyExposed: boolean, runningCount: number, completedCount: number, scoresPublished: number, reviewsPublished: number, needsReviewCount: number, closeBlock: StaffPublicationBlock | null, policy: { score: PublicationMode, review: PublicationMode, origin: PublicationOrigin, frozenAtUtc: string, revision: number } } | null, settings: { numberOfQuestions: number, maxTimeInMinutes: number, selection: ExamQuestionSelection, scheduledAt: string | null, sendAutomatedInvitations: boolean, sendAutomatedResults: boolean, schedule: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null }, scoringPolicy: { passingPercentage: number, correct: number, inCorrect: number, notAnswered: number, negativeScore: boolean, penalizeGuessingStrategy: boolean, origin: ScoringOrigin, frozenAtUtc: string, version: number } | null } };

export type SessionPageFragment = { totalCount: number, pageInfo: { hasNextPage: boolean, endCursor: string | null }, summary: { confirmedCount: number, rosterCount: number, removedCount: number, excludedCount: number, uncreatedCount: number, deliveredCount: number, pendingApproval: number, rejected: number, pending: number, inProgress: number, completed: number, expired: number }, nodes: Array<{ id: string, position: number, submittedAtUtc: string, version: number | null, excluded: boolean, status: RefTestStatus | null, failure: ExamEntryFailure | null, retryExpiresAtUtc: string | null, retryBlockedUntilUtc: string | null, refTestId: string | null, invitationSent: boolean | null, isScheduleOverride: boolean | null, name: string | null, email: string | null, schedule: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null }> };

export type GetExamSessionQueryVariables = Exact<{
  id: string;
  after?: string | null | undefined;
  includeScheduleAction?: boolean;
}>;


export type GetExamSessionQuery = { examSession: { id: string, name: string, title: string, createdAtUtc: string, rosterLockedAtUtc: string | null, version: number, canReschedule?: boolean, roster: { totalCount: number, pageInfo: { hasNextPage: boolean, endCursor: string | null }, summary: { confirmedCount: number, rosterCount: number, removedCount: number, excludedCount: number, uncreatedCount: number, deliveredCount: number, pendingApproval: number, rejected: number, pending: number, inProgress: number, completed: number, expired: number }, nodes: Array<{ id: string, position: number, submittedAtUtc: string, version: number | null, excluded: boolean, status: RefTestStatus | null, failure: ExamEntryFailure | null, retryExpiresAtUtc: string | null, retryBlockedUntilUtc: string | null, refTestId: string | null, invitationSent: boolean | null, isScheduleOverride: boolean | null, name: string | null, email: string | null, schedule: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null }> }, settings: { numberOfQuestions: number, maxTimeInMinutes: number, selection: ExamQuestionSelection, scheduledAt: string | null, sendAutomatedInvitations: boolean, sendAutomatedResults: boolean, schedule: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null }, scoringPolicy: { passingPercentage: number, correct: number, inCorrect: number, notAnswered: number, negativeScore: boolean, penalizeGuessingStrategy: boolean, origin: ScoringOrigin, frozenAtUtc: string, version: number } | null } } | null };

export type GetExamSessionResultsQueryVariables = Exact<{
  id: string;
  after?: string | null | undefined;
  includeScheduleAction?: boolean;
  includePublication?: boolean;
}>;


export type GetExamSessionResultsQuery = { examSession: { id: string, name: string, title: string, createdAtUtc: string, rosterLockedAtUtc: string | null, version: number, canReschedule?: boolean, roster: { totalCount: number, summary: { gradedCount: number | null, meanPercentage: number | null, withdrawnCount: number | null, anonymizedCount: number | null, confirmedCount: number, rosterCount: number, removedCount: number, excludedCount: number, uncreatedCount: number, deliveredCount: number, pendingApproval: number, rejected: number, pending: number, inProgress: number, completed: number, expired: number }, nodes: Array<{ percentage: number | null, scoringOutcome: ScoringOutcome | null, passingPercentage: number | null, questionScore: number | null, answerScore: number | null, answerTotal: number | null, id: string, position: number, submittedAtUtc: string, version: number | null, excluded: boolean, status: RefTestStatus | null, failure: ExamEntryFailure | null, retryExpiresAtUtc: string | null, retryBlockedUntilUtc: string | null, refTestId: string | null, invitationSent: boolean | null, isScheduleOverride: boolean | null, name: string | null, email: string | null, schedule: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null }>, pageInfo: { hasNextPage: boolean, endCursor: string | null } }, publication?: { cycle: number, closedAtUtc: string | null, nextCheckUtc: string | null, latestStartBeforeUtc: string, answerKeyExposed: boolean, runningCount: number, completedCount: number, scoresPublished: number, reviewsPublished: number, needsReviewCount: number, closeBlock: StaffPublicationBlock | null, policy: { score: PublicationMode, review: PublicationMode, origin: PublicationOrigin, frozenAtUtc: string, revision: number } } | null, settings: { numberOfQuestions: number, maxTimeInMinutes: number, selection: ExamQuestionSelection, scheduledAt: string | null, sendAutomatedInvitations: boolean, sendAutomatedResults: boolean, schedule: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null }, scoringPolicy: { passingPercentage: number, correct: number, inCorrect: number, notAnswered: number, negativeScore: boolean, penalizeGuessingStrategy: boolean, origin: ScoringOrigin, frozenAtUtc: string, version: number } | null } } | null };

export type GetExamSessionsQueryVariables = Exact<{
  after?: string | null | undefined;
}>;


export type GetExamSessionsQuery = { examSessions: { totalCount: number, nodes: Array<{ id: string, name: string, title: string, createdAtUtc: string, rosterLockedAtUtc: string | null }>, pageInfo: { hasNextPage: boolean, endCursor: string | null } } };

export type ExamSessionsInvalidatedSubscriptionVariables = Exact<{ [key: string]: never; }>;


export type ExamSessionsInvalidatedSubscription = { refTestsUpdated:
    | { __typename: 'ExamSessionPublicationChanged' }
    | { __typename: 'ExamSessionRescheduled' }
    | { __typename: 'RefTestAnonymized' }
    | { __typename: 'RefTestApproved' }
    | { __typename: 'RefTestCompleted' }
    | { __typename: 'RefTestCreated' }
    | { __typename: 'RefTestDeleted' }
    | { __typename: 'RefTestExpired' }
    | { __typename: 'RefTestInvitationSent' }
    | { __typename: 'RefTestPublicationChanged' }
    | { __typename: 'RefTestRejected' }
    | { __typename: 'RefTestRescheduled' }
    | { __typename: 'RefTestReset' }
    | { __typename: 'RefTestResultSent' }
    | { __typename: 'RefTestRevived' }
    | { __typename: 'RefTestStarted' }
   };

export type PreviewExamSessionPublicationQueryVariables = Exact<{
  id: string;
  action: ReleaseAction;
  first?: number;
  offset?: number;
  fingerprint?: string | null | undefined;
}>;


export type PreviewExamSessionPublicationQuery = { previewExamSessionPublication: { fingerprint: string, expiresAtUtc: string, cycle: number | null, closed: boolean, eligible: number, alreadyReleased: number, excluded: number, blocked: number, scores: number, reviews: number, scoreEmails: number, reviewEmails: number, implicitReview: boolean, totalCount: number, rows: Array<{ fullName: string, completed: boolean, previouslyScored: boolean, previouslyReviewed: boolean, releasesScore: boolean, releasesReview: boolean, reason: PublicationBlock, notification: PublicationContent, needsReview: boolean }> } };

export type PublishExamSessionResultsMutationVariables = Exact<{
  input: PublishExamSessionResultsInput;
}>;


export type PublishExamSessionResultsMutation = { publishExamSessionResults: { publicationConfirmation: { scoresReleased: number, reviewsReleased: number, notifications: number, replayed: boolean, refreshFailed: boolean } | null } };

export type RescheduleExamSessionMutationVariables = Exact<{
  input: RescheduleExamSessionInput;
}>;


export type RescheduleExamSessionMutation = { rescheduleExamSession: { scheduleChangePayload: { errorCode: string | null, previewFingerprint: string | null, reopeningRequired: boolean, answerKeyExposed: boolean, affectedCount: number, deliveredCount: number, excludedCount: number, isOverride: boolean, applied: boolean, refreshFailed: boolean, previous: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null, proposed: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null } | null } };

export type RetryExamSessionEntriesMutationVariables = Exact<{
  input: RetryExamSessionEntriesInput;
}>;


export type RetryExamSessionEntriesMutation = { retryExamSessionEntries: { examSessionReceipt: { sessionId: string, version: number, accepted: number, failed: number, replayed: boolean, rows: Array<{ rowKey: string, entryId: string, failure: ExamEntryFailure | null }> } | null } };

export type AddParticipantGroupMemberMutationVariables = Exact<{
  input: AddParticipantGroupMemberInput;
}>;


export type AddParticipantGroupMemberMutation = { addParticipantGroupMember: { id: string | null, version: string | null, errorCode: string | null } };

export type CorrectParticipantGroupMemberMutationVariables = Exact<{
  input: CorrectParticipantGroupMemberInput;
}>;


export type CorrectParticipantGroupMemberMutation = { correctParticipantGroupMember: { id: string | null, version: string | null, errorCode: string | null } };

export type CreateParticipantGroupMutationVariables = Exact<{
  input: CreateParticipantGroupInput;
}>;


export type CreateParticipantGroupMutation = { createParticipantGroup: { id: string | null, version: string | null, errorCode: string | null } };

export type CreateRefTestsFromGroupsMutationVariables = Exact<{
  input: CreateRefTestsInput;
}>;


export type CreateRefTestsFromGroupsMutation = { createRefTests: { createRefTestsResult: { totalRequested: number, successfullyCreated: number, failed: number, errors: Array<{ inputIndex: number | null }> } | null } };

export type GetParticipantGroupMembersQueryVariables = Exact<{
  purpose: ParticipantGroupPurpose;
  groupId: string;
  expectedVersion: string;
  offset: number;
  limit: number;
}>;


export type GetParticipantGroupMembersQuery = { participantGroupMembers: { hasMore: boolean, items: Array<{ id: string, version: string, firstName: string, lastName: string, email: string, confirmedAtUtc: string, expiresAtUtc: string }> } };

export type GetParticipantGroupsQueryVariables = Exact<{
  purpose: ParticipantGroupPurpose;
  search?: string | null | undefined;
  offset: number;
  limit: number;
}>;


export type GetParticipantGroupsQuery = { participantGroups: { hasMore: boolean, items: Array<{ id: string, name: string, version: string, count: number }> } };

export type RemoveParticipantGroupMemberMutationVariables = Exact<{
  input: RemoveParticipantGroupMemberInput;
}>;


export type RemoveParticipantGroupMemberMutation = { removeParticipantGroupMember: { id: string | null, version: string | null, errorCode: string | null } };

export type RenameParticipantGroupMutationVariables = Exact<{
  input: RenameParticipantGroupInput;
}>;


export type RenameParticipantGroupMutation = { renameParticipantGroup: { id: string | null, version: string | null, errorCode: string | null } };

export type RenewParticipantGroupMemberMutationVariables = Exact<{
  input: RenewParticipantGroupMemberInput;
}>;


export type RenewParticipantGroupMemberMutation = { renewParticipantGroupMember: { id: string | null, version: string | null, errorCode: string | null } };

export type RetireParticipantGroupMutationVariables = Exact<{
  input: RetireParticipantGroupInput;
}>;


export type RetireParticipantGroupMutation = { retireParticipantGroup: { id: string | null, version: string | null, errorCode: string | null } };

export type ApplyMailboxReviewMutationVariables = Exact<{
  input: ApplyMailboxReviewInput;
}>;


export type ApplyMailboxReviewMutation = { applyMailboxReview: { errorCode: string | null } };

export type PreviewMailboxReviewMutationVariables = Exact<{
  input: PreviewMailboxReviewInput;
}>;


export type PreviewMailboxReviewMutation = { previewMailboxReview: { availableActions: Array<MailboxReviewAction>, raisedAtUtc: string | null, reviewDueAtUtc: string | null, interruption: MailboxInterruptionKind | null, receivedAtUtc: string | null, confirmation: string | null, errorCode: string | null } };

export type CreateRefTestTemplateMutationVariables = Exact<{
  input: CreateRefTestTemplateInput;
}>;


export type CreateRefTestTemplateMutation = { createRefTestTemplate: { id: string | null, version: string | null, errorCode: string | null, problems: Array<{ field: string, code: string, position: number | null }> } };

export type GetRefTestTemplatesQueryVariables = Exact<{
  inSession: boolean;
  search?: string | null | undefined;
  offset: number;
  limit: number;
}>;


export type GetRefTestTemplatesQuery = { refTestTemplates: { hasMore: boolean, items: Array<{ id: string, name: string, version: string }> } };

export type PreviewRefTestTemplateQueryVariables = Exact<{
  id: string;
  expectedVersion: string;
  inSession: boolean;
}>;


export type PreviewRefTestTemplateQuery = { previewRefTestTemplate: { id: string, name: string, version: string, selection: ExamQuestionSelection | null, numberOfQuestions: number, specificQuestionNumbers: Array<string> | null, maxTimeInMinutes: number, invitationMode: InvitationMode | null, sendAutomatedResults: boolean | null, inheritScoring: boolean, inheritPublication: boolean, defaults: { marker: string, validitySeconds: number, scoring: { passingPercentage: number, correct: number, inCorrect: number, notAnswered: number, negativeScore: boolean, penalizeGuessingStrategy: boolean }, publication: { revision: number, score: PublicationMode, review: PublicationMode, scoreModes: Array<PublicationMode>, reviewModes: Array<PublicationMode> } }, scoringOverride: { passingPercentage: number, inCorrect: number, notAnswered: number, negativeScore: boolean, penalizeGuessingStrategy: boolean } | null, publicationOverride: { score: PublicationMode, review: PublicationMode } | null, problems: Array<{ field: string, code: string, position: number | null }> } };

export type RetireRefTestTemplateMutationVariables = Exact<{
  input: RetireRefTestTemplateInput;
}>;


export type RetireRefTestTemplateMutation = { retireRefTestTemplate: { id: string | null, version: string | null, errorCode: string | null, problems: Array<{ field: string, code: string, position: number | null }> } };

export type UpdateRefTestTemplateMutationVariables = Exact<{
  input: UpdateRefTestTemplateInput;
}>;


export type UpdateRefTestTemplateMutation = { updateRefTestTemplate: { id: string | null, version: string | null, errorCode: string | null, problems: Array<{ field: string, code: string, position: number | null }> } };

export type AcceptPrivacyNoticeMutationVariables = Exact<{
  input: AcceptPrivacyNoticeInput;
}>;


export type AcceptPrivacyNoticeMutation = { acceptPrivacyNotice: { participantRefTest: { id: string, noticeReceiptId: string | null } | null, errors: Array<
      | { __typename: 'PrivacyNoticeChangedError' }
      | { __typename: 'PrivacyNoticeUnavailableError' }
      | { __typename: 'RefTestNotFoundError', message: string }
      | { __typename: 'RefTestValidationError', message: string }
    > | null } };

export type CompleteRefTestMutationVariables = Exact<{
  input: CompleteRefTestInput;
  includePublication?: boolean;
}>;


export type CompleteRefTestMutation = { completeRefTest: { participantRefTest: { id: string, scoreAvailability?: ParticipantResultAvailability, reviewAvailability?: ParticipantResultAvailability, questionScore: number | null, questionTotal: number, answerScore: number | null, answerTotal: number | null, percentage: number | null, scoringOutcome: ScoringOutcome | null, passingPercentage: number | null, sendResultsAutomatically: boolean, resultsSent: boolean } | null } };

export type ConfirmPersonalDataExportMutationVariables = Exact<{
  input: ConfirmPersonalDataExportInput;
}>;


export type ConfirmPersonalDataExportMutation = { confirmPersonalDataExport: { personalDataExportConfirmationResult: { confirmed: boolean } | null } };

export type ConfirmPrivacyWithdrawalMutationVariables = Exact<{
  input: ConfirmPrivacyWithdrawalInput;
}>;


export type ConfirmPrivacyWithdrawalMutation = { confirmPrivacyWithdrawal: { privacyWithdrawalConfirmationResult: { accepted: boolean } | null } };

export type CreateRefTestSessionMutationVariables = Exact<{
  input: CreateRefTestSessionInput;
}>;


export type CreateRefTestSessionMutation = { createRefTestSession: { participantSessionDto: { sessionToken: string } | null, errors: Array<
      | { __typename: 'PrivacyNoticeChangedError' }
      | { __typename: 'PrivacyNoticeUnavailableError' }
      | { __typename: 'RefTestNotFoundError', message: string }
      | { __typename: 'RefTestValidationError', message: string }
    > | null } };

export type RequestPersonalDataExportMutationVariables = Exact<{
  input: RequestPersonalDataExportInput;
}>;


export type RequestPersonalDataExportMutation = { requestPersonalDataExport: { personalDataExportRequestAcknowledgement: { acknowledged: boolean } | null } };

export type RequestPrivacyWithdrawalMutationVariables = Exact<{
  input: RequestPrivacyWithdrawalInput;
}>;


export type RequestPrivacyWithdrawalMutation = { requestPrivacyWithdrawal: { privacyWithdrawalRequestAcknowledgement: { acknowledged: boolean } | null } };

export type SaveRefTestProgressMutationVariables = Exact<{
  input: SaveRefTestProgressInput;
}>;


export type SaveRefTestProgressMutation = { saveRefTestProgress: { participantRefTest: { id: string, currentQuestionIndex: number | null, selectedAnswerIds: Array<string> } | null } };

export type StartRefTestMutationVariables = Exact<{
  input: StartRefTestInput;
}>;


export type StartRefTestMutation = { startRefTest: { participantRefTest: { id: string, startedAt: string | null, status: RefTestStatus, availability: ParticipantAvailability, serverTimeUtc: string, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, maxTimeInMinutes: number, currentQuestionIndex: number | null, selectedAnswerIds: Array<string>, questions: Array<{ id: string, phrase: unknown, answers: Array<{ id: string, phrase: unknown }> } | null> | null } | null, errors: Array<
      | { __typename: 'InvalidRefTestStatusError', message: string }
      | { __typename: 'PrivacyNoticeChangedError' }
      | { __typename: 'PrivacyNoticeUnavailableError' }
      | { __typename: 'RefTestExpiredError', message: string }
      | { __typename: 'RefTestNotFoundError', message: string }
      | { __typename: 'RefTestValidationError', message: string }
    > | null } };

export type WithdrawConsentMutationVariables = Exact<{
  input: WithdrawConsentInput;
}>;


export type WithdrawConsentMutation = { withdrawConsent: { boolean: boolean | null, errors: Array<
      | { __typename: 'RefTestNotFoundError', message: string }
      | { __typename: 'RefTestValidationError' }
    > | null } };

export type GetPrivacyNoticeQueryVariables = Exact<{
  revision?: string | null | undefined;
  language?: string | null | undefined;
}>;


export type GetPrivacyNoticeQuery = { privacyNotice: { controllerName: string, controllerAddress: string, contactEmail: string, noticeVersion: string, noticeEffectiveDate: string, retentionYears: number, revision: string, currentRevision: string, superseded: boolean, format: number, serverTimeUtc: string, refreshAtUtc: string, document: { language: string, consent: string, linkLabel: string, title: string, updated: string, sections: Array<{ key: string, title: string, paragraphs: Array<string>, linkLabel: string | null }> } } | null };

export type GetRefTestByTokenQueryVariables = Exact<{
  token: string;
  includePublication?: boolean;
  includeNotice?: boolean;
}>;


export type GetRefTestByTokenQuery = { refTestByToken:
    | { __typename: 'InvalidRefTestStatusError', message: string }
    | { __typename: 'ParticipantRefTest', id: string, noticeOfferRevision?: string | null, name: string, email: string, numberOfQuestions: number, maxTimeInMinutes: number, resultsSent: boolean, status: RefTestStatus, availability: ParticipantAvailability, scoreAvailability?: ParticipantResultAvailability, reviewAvailability?: ParticipantResultAvailability, serverTimeUtc: string, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, startedAt: string | null, currentQuestionIndex: number | null, selectedAnswerIds: Array<string>, questionScore: number | null, questionTotal: number, answerScore: number | null, answerTotal: number | null, percentage: number | null, scoringOutcome: ScoringOutcome | null, passingPercentage: number | null, sendResultsAutomatically: boolean, questions: Array<{ id: string, number: string | null, phrase: unknown, answers: Array<{ id: string, number: string | null, phrase: unknown, isCorrect: boolean | null }> } | null> | null }
    | { __typename: 'RefTestExpiredError', message: string }
    | { __typename: 'RefTestNotFoundError', message: string }
   };

export type GetResultsEmailDelayMinutesQueryVariables = Exact<{ [key: string]: never; }>;


export type GetResultsEmailDelayMinutesQuery = { resultsEmailDelayMinutes: number };

export type GetScoreConfigurationQueryVariables = Exact<{ [key: string]: never; }>;


export type GetScoreConfigurationQuery = { scoreConfiguration: { passingPercentage: number, correct: number, inCorrect: number, notAnswered: number, negativeScore: boolean, penalizeGuessingStrategy: boolean } };

export type RefTestSessionLockSubscriptionVariables = Exact<{
  token: string;
  sessionId: string;
}>;


export type RefTestSessionLockSubscription = { refTestSessionLock: { status: RefTestSessionStatus } };

export type RefTestTimeExtendedSubscriptionVariables = Exact<{
  token: string;
}>;


export type RefTestTimeExtendedSubscription = { refTestTimeExtended: { id: string, newMaxTimeInMinutes: number } };

export type ApproveRefTestsMutationVariables = Exact<{
  input: ApproveRefTestsInput;
}>;


export type ApproveRefTestsMutation = { approveRefTests: { approveRefTestsResult: { totalRequested: number, successfullyApproved: number, failed: number, approvedRefTests: Array<{ id: string, status: RefTestStatus, createdAt: string, invitationSent: boolean }>, errors: Array<{ refTestId: string, errorCode: string, errorMessage: string }> } | null } };

export type CreateRefTestsMutationVariables = Exact<{
  input: CreateRefTestsInput;
}>;


export type CreateRefTestsMutation = { createRefTests: { createRefTestsResult: { totalRequested: number, successfullyCreated: number, failed: number, errors: Array<{ errorMessage: string, user: { firstName: string, lastName: string, email: string } }> } | null } };

export type DeleteRefTestsMutationVariables = Exact<{
  input: DeleteRefTestsInput;
}>;


export type DeleteRefTestsMutation = { deleteRefTests: { deleteRefTestsResult: { totalRequested: number, successfullyDeleted: number, failed: number, deletedRefTests: Array<{ id: string, status: RefTestStatus }>, errors: Array<{ refTestId: string, errorMessage: string }> } | null } };

export type ExtendRefTestTimeMutationVariables = Exact<{
  input: ExtendRefTestTimeInput;
}>;


export type ExtendRefTestTimeMutation = { extendRefTestTime: { refTest: { id: string, maxTimeInMinutes: number } | null, errors: Array<{ message: string }> | null } };

export type PublishRefTestResultsMutationVariables = Exact<{
  input: PublishRefTestResultsInput;
}>;


export type PublishRefTestResultsMutation = { publishRefTestResults: { publicationConfirmation: { scoresReleased: number, reviewsReleased: number, notifications: number, replayed: boolean, refreshFailed: boolean } | null } };

export type RegenerateRefTestTokenMutationVariables = Exact<{
  input: RegenerateRefTestTokenInput;
}>;


export type RegenerateRefTestTokenMutation = { regenerateRefTestToken: { refTest: { id: string } | null, errors: Array<{ message: string }> | null } };

export type RejectRefTestsMutationVariables = Exact<{
  input: RejectRefTestsInput;
}>;


export type RejectRefTestsMutation = { rejectRefTests: { rejectRefTestsResult: { totalRequested: number, successfullyRejected: number, failed: number, rejectedRefTests: Array<{ id: string, status: RefTestStatus, rejectionReason: string | null }>, errors: Array<{ refTestId: string, errorMessage: string }> } | null } };

export type ScheduleChangeFragment = { errorCode: string | null, previewFingerprint: string | null, reopeningRequired: boolean, answerKeyExposed: boolean, affectedCount: number, deliveredCount: number, excludedCount: number, isOverride: boolean, applied: boolean, refreshFailed: boolean, previous: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null, proposed: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null };

export type RescheduleRefTestMutationVariables = Exact<{
  input: RescheduleRefTestInput;
}>;


export type RescheduleRefTestMutation = { rescheduleRefTest: { scheduleChangePayload: { errorCode: string | null, previewFingerprint: string | null, reopeningRequired: boolean, answerKeyExposed: boolean, affectedCount: number, deliveredCount: number, excludedCount: number, isOverride: boolean, applied: boolean, refreshFailed: boolean, previous: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null, proposed: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null } | null } };

export type ResetRefTestsMutationVariables = Exact<{
  input: ResetRefTestsInput;
  includeResults?: boolean;
}>;


export type ResetRefTestsMutation = { resetRefTests: { resetRefTestsResult: { totalRequested: number, successfullyReset: number, failed: number, resetRefTests: Array<{ id: string, status: RefTestStatus, createdAt: string, invitationSent: boolean, resultsSent?: boolean, startedAt: string | null, completedAt: string | null, questionScore?: number | null, answerScore?: number | null, questionTotal?: number, answerTotal?: number | null, percentage?: number | null }>, errors: Array<{ refTestId: string, errorCode: string, reopeningFingerprint: string | null, answerKeyExposed: boolean, errorMessage: string }> } | null } };

export type ReviveRefTestsMutationVariables = Exact<{
  input: ReviveRefTestsInput;
}>;


export type ReviveRefTestsMutation = { reviveRefTests: { reviveRefTestsResult: { totalRequested: number, successfullyRevived: number, failed: number, revivedRefTests: Array<{ id: string, status: RefTestStatus, createdAt: string, invitationSent: boolean }>, errors: Array<{ refTestId: string, errorCode: string, reopeningFingerprint: string | null, answerKeyExposed: boolean, errorMessage: string }> } | null } };

export type SendRefTestInvitationsMutationVariables = Exact<{
  input: SendInvitationsInput;
}>;


export type SendRefTestInvitationsMutation = { sendInvitations: { sendInvitationsResult: { totalRequested: number, successfullySent: number, failed: number, sentRefTests: Array<{ id: string, invitationSent: boolean }>, errors: Array<{ refTestId: string, errorMessage: string, errorCode: string | null, user: { firstName: string, lastName: string, email: string } | null }> } | null } };

export type SendReportMutationVariables = Exact<{
  input: SendReportInput;
}>;


export type SendReportMutation = { sendReport: { sendReportResult: { success: boolean, message: string, errorCode: string | null, refTestCount: number } | null } };

export type SendRefTestResultsMutationVariables = Exact<{
  input: SendResultsInput;
}>;


export type SendRefTestResultsMutation = { sendResults: { sendResultsResult: { totalRequested: number, successfullySent: number, failed: number, sentRefTests: Array<{ id: string, resultsSent: boolean }>, errors: Array<{ refTestId: string, errorMessage: string, errorCode: string, user: { firstName: string, lastName: string, email: string } | null }> } | null } };

export type UpdateRefTestConfigurationMutationVariables = Exact<{
  input: UpdateRefTestConfigurationInput;
}>;


export type UpdateRefTestConfigurationMutation = { updateRefTestConfiguration: { refTest: { id: string, numberOfQuestions: number, maxTimeInMinutes: number, title: { id: string, value: string } | null } | null, errors: Array<{ message: string }> | null } };

export type UpdateRefTestDetailsMutationVariables = Exact<{
  input: UpdateRefTestDetailsInput;
}>;


export type UpdateRefTestDetailsMutation = { updateRefTestDetails: { refTest: { id: string, recipientCorrectionOutcome: RecipientCorrectionOutcome | null } | null, errors: Array<
      | { __typename: 'InvalidRefTestStatusError' }
      | { __typename: 'RefTestNotFoundError' }
    > | null } };

export type UpdateRefTestNotificationSettingsMutationVariables = Exact<{
  input: UpdateRefTestNotificationSettingsInput;
}>;


export type UpdateRefTestNotificationSettingsMutation = { updateRefTestNotificationSettings: { refTest: { id: string, sendInvitationsAutomatically: boolean, sendResultsAutomatically: boolean } | null, errors: Array<
      | { message: string }
      | Record<PropertyKey, never>
    > | null } };

export type GetEnabledLanguagesQueryVariables = Exact<{ [key: string]: never; }>;


export type GetEnabledLanguagesQuery = { enabledLanguages: Array<string> };

export type GetExamCreationDefaultsQueryVariables = Exact<{
  inSession: boolean;
}>;


export type GetExamCreationDefaultsQuery = { examCreationDefaults: { marker: string, validitySeconds: number, scoring: { passingPercentage: number, correct: number, inCorrect: number, notAnswered: number, negativeScore: boolean, penalizeGuessingStrategy: boolean }, publication: { revision: number, score: PublicationMode, review: PublicationMode, scoreModes: Array<PublicationMode>, reviewModes: Array<PublicationMode> } } };

export type GetIdentityProviderQueryVariables = Exact<{ [key: string]: never; }>;


export type GetIdentityProviderQuery = { identityProvider: string };

export type GetPublicationDefaultsQueryVariables = Exact<{
  inSession: boolean;
}>;


export type GetPublicationDefaultsQuery = { publicationDefaults: { score: PublicationMode, review: PublicationMode, revision: number, scoreModes: Array<PublicationMode>, reviewModes: Array<PublicationMode> } };

export type GetQuestionsByNumberQueryVariables = Exact<{
  numbers: Array<string> | string;
}>;


export type GetQuestionsByNumberQuery = { questionsByNumber: Array<{ id: string, number: string, phrase: unknown }> };

export type StaffScheduleFragment = { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null };

export type GetRefTestByIdQueryVariables = Exact<{
  id: string | number;
  skipQuestions?: boolean;
  includeScheduleAction?: boolean;
}>;


export type GetRefTestByIdQuery = { refTest:
    | { __typename: 'RefTest', id: string, firstName: string, lastName: string, name: string, email: string, invitationSent: boolean, resultsSent: boolean, sendInvitationsAutomatically: boolean, sendResultsAutomatically: boolean, status: RefTestStatus, numberOfQuestions: number, maxTimeInMinutes: number, scheduledAt: string | null, version: number, canReschedule?: boolean, startedAt: string | null, completedAt: string | null, questionScore: number | null, answerScore: number | null, questionTotal: number, answerTotal: number | null, percentage: number | null, scoringOutcome: ScoringOutcome | null, selectedAnswerIds?: Array<string>, rejectionReason: string | null, isAnonymized: boolean, anonymizedAt: string | null, language: string | null, title: { id: string, value: string } | null, publication: { examSessionId: string | null, cycle: number | null, closedAtUtc: string | null, nextCheckUtc: string | null, answerKeyExposed: boolean, scorePublishedAtUtc: string | null, reviewPublishedAtUtc: string | null, scoreTrigger: PublicationTrigger | null, reviewTrigger: PublicationTrigger | null, scoreCycle: number | null, reviewCycle: number | null, scoreBlock: StaffPublicationBlock | null, reviewBlock: StaffPublicationBlock | null, needsReview: boolean, policy: { score: PublicationMode, review: PublicationMode, origin: PublicationOrigin, frozenAtUtc: string, revision: number } } | null, schedule: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null, scoringPolicy: { passingPercentage: number, correct: number, inCorrect: number, notAnswered: number, negativeScore: boolean, penalizeGuessingStrategy: boolean, origin: ScoringOrigin, frozenAtUtc: string, version: number } | null, questions?: Array<{ id: string, number: string, phrase: unknown, answers: Array<{ id: string, number: string | null, phrase: unknown, isCorrect: boolean }> } | null> | null }
    | { __typename: 'RefTestNotFoundError', message: string }
   };

export type GetRefTestEditabilityQueryVariables = Exact<{
  id: string | number;
}>;


export type GetRefTestEditabilityQuery = { refTest:
    | { __typename: 'RefTest', id: string, canEditParticipantDetails: boolean }
    | { __typename: 'RefTestNotFoundError' }
   };

export type GetRefTestsAllCountsQueryVariables = Exact<{
  allWhere?: RefTestFilterInput | null | undefined;
  pendingWhere?: RefTestFilterInput | null | undefined;
  inProgressWhere?: RefTestFilterInput | null | undefined;
  completedWhere?: RefTestFilterInput | null | undefined;
  expiredWhere?: RefTestFilterInput | null | undefined;
  pendingApprovalWhere?: RefTestFilterInput | null | undefined;
  rejectedWhere?: RefTestFilterInput | null | undefined;
}>;


export type GetRefTestsAllCountsQuery = { all: { totalCount: number } | null, pending: { totalCount: number } | null, inProgress: { totalCount: number } | null, completed: { totalCount: number } | null, expired: { totalCount: number } | null, pendingApproval: { totalCount: number } | null, rejected: { totalCount: number } | null };

export type GetRefTestsQueryVariables = Exact<{
  includeResults?: boolean;
  first?: number | null | undefined;
  after?: string | null | undefined;
  where?: RefTestFilterInput | null | undefined;
  order?: Array<RefTestSortInput> | RefTestSortInput | null | undefined;
}>;


export type GetRefTestsQuery = { refTests: { totalCount: number, edges: Array<{ cursor: string, node: { id: string, firstName: string, lastName: string, name: string, email: string, invitationSent: boolean, resultsSent?: boolean, sendInvitationsAutomatically: boolean, sendResultsAutomatically: boolean, status: RefTestStatus, createdAt: string, numberOfQuestions: number, maxTimeInMinutes: number, scheduledAt: string | null, startedAt: string | null, completedAt: string | null, questionScore?: number | null, answerScore?: number | null, questionTotal?: number, answerTotal?: number | null, percentage?: number | null, scoringOutcome?: ScoringOutcome | null, language?: string | null, rejectionReason?: string | null, isAnonymized?: boolean, title: { id: string, value: string } | null, schedule: { mode: InvitationMode, invitationAtUtc: string | null, opensAtUtc: string, startBeforeUtc: string, timeZoneId: string, validitySeconds: number | null } | null, scoringPolicy?: { passingPercentage: number } | null } }> | null, pageInfo: { hasNextPage: boolean, endCursor: string | null } } | null };

export type GetRefTestTitlesQueryVariables = Exact<{
  first: number;
  after?: string | null | undefined;
  where?: RefTestTitleFilterInput | null | undefined;
  order?: Array<RefTestTitleSortInput> | RefTestTitleSortInput | null | undefined;
}>;


export type GetRefTestTitlesQuery = { refTestTitles: { totalCount: number, edges: Array<{ cursor: string, node: { id: string, value: string } }> | null, pageInfo: { hasNextPage: boolean, endCursor: string | null } } | null };

export type PreviewRefTestPublicationQueryVariables = Exact<{
  id: string | number;
  action: ReleaseAction;
  first?: number;
  offset?: number;
  fingerprint?: string | null | undefined;
}>;


export type PreviewRefTestPublicationQuery = { previewRefTestPublication: { fingerprint: string, expiresAtUtc: string, cycle: number | null, closed: boolean, eligible: number, alreadyReleased: number, excluded: number, blocked: number, scores: number, reviews: number, scoreEmails: number, reviewEmails: number, implicitReview: boolean, totalCount: number, rows: Array<{ fullName: string, completed: boolean, previouslyScored: boolean, previouslyReviewed: boolean, releasesScore: boolean, releasesReview: boolean, reason: PublicationBlock, notification: PublicationContent, needsReview: boolean }> } };

export type SearchQuestionsByNumberQueryVariables = Exact<{
  number?: string | null | undefined;
}>;


export type SearchQuestionsByNumberQuery = { searchQuestionsByNumber: Array<{ id: string, number: string, phrase: unknown }> };

export type RefTestUpdatedSubscriptionVariables = Exact<{
  id: string | number;
}>;


export type RefTestUpdatedSubscription = { refTestUpdated:
    | { __typename: 'ExamSessionPublicationChanged' }
    | { __typename: 'ExamSessionRescheduled' }
    | { __typename: 'RefTestAnonymized', id: string, status: RefTestStatus, name: string, email: string }
    | { __typename: 'RefTestApproved', id: string, oldStatus: RefTestStatus, status: RefTestStatus, approvedAt: string, createdAt: string }
    | { __typename: 'RefTestCompleted', id: string, status: RefTestStatus, completedAt: string }
    | { __typename: 'RefTestCreated', id: string, firstName: string, lastName: string, createdAt: string, scheduledAt: string | null }
    | { __typename: 'RefTestDeleted', id: string }
    | { __typename: 'RefTestExpired', id: string, status: RefTestStatus }
    | { __typename: 'RefTestInvitationSent', id: string }
    | { __typename: 'RefTestPublicationChanged' }
    | { __typename: 'RefTestRejected', id: string, status: RefTestStatus, reason: string, rejectedAt: string }
    | { __typename: 'RefTestRescheduled', id: string }
    | { __typename: 'RefTestReset', id: string, oldStatus: RefTestStatus, status: RefTestStatus, resetType: RefTestResetType, createdAt: string, invitationSent: boolean }
    | { __typename: 'RefTestResultSent', id: string }
    | { __typename: 'RefTestRevived', id: string, status: RefTestStatus, createdAt: string, invitationSent: boolean }
    | { __typename: 'RefTestStarted', id: string, status: RefTestStatus, startedAt: string }
   };

export type RefTestsUpdatedSubscriptionVariables = Exact<{
  includeResults?: boolean;
}>;


export type RefTestsUpdatedSubscription = { refTestsUpdated:
    | { __typename: 'ExamSessionPublicationChanged' }
    | { __typename: 'ExamSessionRescheduled', sessionId: string }
    | { __typename: 'RefTestAnonymized', id: string, status: RefTestStatus, name: string, email: string }
    | { __typename: 'RefTestApproved', id: string, oldStatus: RefTestStatus, status: RefTestStatus, approvedAt: string, createdAt: string }
    | { __typename: 'RefTestCompleted', id: string, status: RefTestStatus, completedAt: string }
    | { __typename: 'RefTestCreated', id: string, name: string, email: string, titleId: string | null, titleValue: string | null, invitationSent: boolean, resultsSent?: boolean, sendInvitationsAutomatically: boolean, sendResultsAutomatically: boolean, status: RefTestStatus, numberOfQuestions: number, maxTimeInMinutes: number, firstName: string, lastName: string, createdAt: string, scheduledAt: string | null }
    | { __typename: 'RefTestDeleted', id: string, status: RefTestStatus }
    | { __typename: 'RefTestExpired', id: string, status: RefTestStatus }
    | { __typename: 'RefTestInvitationSent', id: string }
    | { __typename: 'RefTestPublicationChanged' }
    | { __typename: 'RefTestRejected', id: string, status: RefTestStatus, reason?: string, rejectedAt: string }
    | { __typename: 'RefTestRescheduled', id: string }
    | { __typename: 'RefTestReset', id: string, oldStatus: RefTestStatus, status: RefTestStatus, resetType: RefTestResetType, createdAt: string, invitationSent: boolean }
    | { __typename: 'RefTestResultSent', id: string }
    | { __typename: 'RefTestRevived', id: string, status: RefTestStatus, createdAt: string, invitationSent: boolean }
    | { __typename: 'RefTestStarted', id: string, status: RefTestStatus, startedAt: string }
   };

export type ApplyApplicationSettingsMutationVariables = Exact<{
  input: ApplyApplicationSettingsInput;
}>;


export type ApplyApplicationSettingsMutation = { applyApplicationSettings: { revision: string | null, errorCode: string | null, errorId: SettingId | null } };

export type GetApplicationSettingsQueryVariables = Exact<{ [key: string]: never; }>;


export type GetApplicationSettingsQuery = { applicationSettings: { revision: string, requiredLanguage: string, queues: { observedAtUtc: string, categories: Array<{ id: SettingId, pending: number, held: number, processing: number }> } | null, entries: Array<{ key: string, group: string, access: SettingAccess, consumer: SettingConsumer, id: SettingId | null, kind: SettingKind, minimum: number | null, maximum: number | null, unit: string | null, impact: SettingImpact, source: SettingSource | null, inheritedSource: SettingSource | null, hasOverride: boolean, feature: { subgroup: string, configured: boolean, available: boolean, requires: Array<SettingId>, anyOf: Array<SettingId>, blockedBy: Array<SettingId>, timing: FeatureImpactKind, existing: ExistingExamEffect, queue: QueueEffect, queueId: SettingId | null } | null, effective: { number: number | null, flag: boolean | null, mode: PublicationMode | null, languages: Array<string> | null } | null, inherited: { number: number | null, flag: boolean | null, mode: PublicationMode | null, languages: Array<string> | null } | null }>, hosts: { canEdit: boolean, drift: boolean, expected: number, reporting: number, workers: number, appliedWorkers: number, activeBatchSize: number | null, activePollingIntervalSeconds: number | null, pendingRestart: boolean } } };

export type PreviewApplicationSettingsMutationVariables = Exact<{
  input: PreviewApplicationSettingsInput;
}>;


export type PreviewApplicationSettingsMutation = { previewApplicationSettings: { confirmation: string | null, expiresAtUtc: string | null, errorCode: string | null, errorId: SettingId | null, queues: { observedAtUtc: string, categories: Array<{ id: SettingId, pending: number, held: number, processing: number }> } | null, featureChanges: Array<{ id: SettingId, direct: boolean, before: { subgroup: string, configured: boolean, available: boolean, requires: Array<SettingId>, anyOf: Array<SettingId>, blockedBy: Array<SettingId>, timing: FeatureImpactKind, existing: ExistingExamEffect, queue: QueueEffect, queueId: SettingId | null }, after: { subgroup: string, configured: boolean, available: boolean, requires: Array<SettingId>, anyOf: Array<SettingId>, blockedBy: Array<SettingId>, timing: FeatureImpactKind, existing: ExistingExamEffect, queue: QueueEffect, queueId: SettingId | null } }>, changes: Array<{ id: SettingId, operation: SettingOperation, source: SettingSource, impact: SettingImpact, consumer: SettingConsumer, pinsInheritedValue: boolean, current: { number: number | null, flag: boolean | null, mode: PublicationMode | null, languages: Array<string> | null }, requested: { number: number | null, flag: boolean | null, mode: PublicationMode | null, languages: Array<string> | null } | null, projected: { number: number | null, flag: boolean | null, mode: PublicationMode | null, languages: Array<string> | null } }> } };

export const SubmissionReceiptFragmentDoc = gql`
    fragment SubmissionReceipt on ExamSessionReceipt {
  sessionId
  version
  accepted
  failed
  replayed
  rows {
    rowKey
    entryId
    failure
  }
}
    `;
export const StaffScheduleFragmentDoc = gql`
    fragment StaffSchedule on StaffSchedule {
  mode
  invitationAtUtc
  opensAtUtc
  startBeforeUtc
  timeZoneId
  validitySeconds
}
    `;
export const SessionOverviewFragmentDoc = gql`
    fragment SessionOverview on ExamSession {
  id
  name
  title
  createdAtUtc
  rosterLockedAtUtc
  version
  canReschedule @include(if: $includeScheduleAction)
  settings {
    numberOfQuestions
    maxTimeInMinutes
    selection
    scheduledAt
    schedule {
      ...StaffSchedule
    }
    sendAutomatedInvitations
    sendAutomatedResults
    scoringPolicy {
      passingPercentage
      correct
      inCorrect
      notAnswered
      negativeScore
      penalizeGuessingStrategy
      origin
      frozenAtUtc
      version
    }
  }
}
    `;
export const SessionHeaderFragmentDoc = gql`
    fragment SessionHeader on ExamSession {
  ...SessionOverview
  publication @include(if: $includePublication) {
    policy {
      score
      review
      origin
      frozenAtUtc
      revision
    }
    cycle
    closedAtUtc
    nextCheckUtc
    latestStartBeforeUtc
    answerKeyExposed
    runningCount
    completedCount
    scoresPublished
    reviewsPublished
    needsReviewCount
    closeBlock
  }
}
    `;
export const SessionPageFragmentDoc = gql`
    fragment SessionPage on ExamSessionRosterConnection {
  totalCount
  pageInfo {
    hasNextPage
    endCursor
  }
  summary {
    confirmedCount
    rosterCount
    removedCount
    excludedCount
    uncreatedCount
    deliveredCount
    pendingApproval
    rejected
    pending
    inProgress
    completed
    expired
  }
  nodes {
    id
    position
    submittedAtUtc
    version
    excluded
    status
    failure
    retryExpiresAtUtc
    retryBlockedUntilUtc
    refTestId
    invitationSent
    isScheduleOverride
    schedule {
      ...StaffSchedule
    }
    name
    email
  }
}
    `;
export const ScheduleChangeFragmentDoc = gql`
    fragment ScheduleChange on ScheduleChangePayload {
  errorCode
  previewFingerprint
  reopeningRequired
  answerKeyExposed
  previous {
    ...StaffSchedule
  }
  proposed {
    ...StaffSchedule
  }
  affectedCount
  deliveredCount
  excludedCount
  isOverride
  applied
  refreshFailed
}
    `;
export const GetAuditLogsDocument = gql`
    query GetAuditLogs($first: Int, $after: String, $where: AuditLogDtoFilterInput, $order: [AuditLogDtoSortInput!]) {
  auditLogs(first: $first, after: $after, where: $where, order: $order) {
    edges {
      cursor
      node {
        seqId
        id
        streamId
        version
        data
        type
        timestamp
        actorName
        actorEmail
        headers
        nodeId
      }
    }
    pageInfo {
      hasNextPage
      endCursor
    }
    totalCount
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetAuditLogsGQL extends Apollo.Query<GetAuditLogsQuery, GetAuditLogsQueryVariables> {
    override document = GetAuditLogsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const AddExamSessionEntriesDocument = gql`
    mutation AddExamSessionEntries($input: AddExamSessionEntriesInput!) {
  addExamSessionEntries(input: $input) {
    examSessionReceipt {
      ...SubmissionReceipt
    }
  }
}
    ${SubmissionReceiptFragmentDoc}`;

  @Injectable({
    providedIn: 'root'
  })
  export class AddExamSessionEntriesGQL extends Apollo.Mutation<AddExamSessionEntriesMutation, AddExamSessionEntriesMutationVariables> {
    override document = AddExamSessionEntriesDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const CreateExamSessionDocument = gql`
    mutation CreateExamSession($input: CreateExamSessionInput!) {
  createExamSession(input: $input) {
    examSessionReceipt {
      ...SubmissionReceipt
    }
  }
}
    ${SubmissionReceiptFragmentDoc}`;

  @Injectable({
    providedIn: 'root'
  })
  export class CreateExamSessionGQL extends Apollo.Mutation<CreateExamSessionMutation, CreateExamSessionMutationVariables> {
    override document = CreateExamSessionDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetExamSessionDocument = gql`
    query GetExamSession($id: UUID!, $after: String, $includeScheduleAction: Boolean! = false) {
  examSession(id: $id) {
    ...SessionOverview
    roster(first: 20, after: $after) {
      ...SessionPage
    }
  }
}
    ${SessionOverviewFragmentDoc}
${StaffScheduleFragmentDoc}
${SessionPageFragmentDoc}`;

  @Injectable({
    providedIn: 'root'
  })
  export class GetExamSessionGQL extends Apollo.Query<GetExamSessionQuery, GetExamSessionQueryVariables> {
    override document = GetExamSessionDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetExamSessionResultsDocument = gql`
    query GetExamSessionResults($id: UUID!, $after: String, $includeScheduleAction: Boolean! = false, $includePublication: Boolean! = false) {
  examSession(id: $id) {
    ...SessionHeader
    roster(first: 20, after: $after) {
      ...SessionPage
      summary {
        gradedCount
        meanPercentage
        withdrawnCount
        anonymizedCount
      }
      nodes {
        percentage
        scoringOutcome
        passingPercentage
        questionScore
        answerScore
        answerTotal
      }
    }
  }
}
    ${SessionHeaderFragmentDoc}
${SessionOverviewFragmentDoc}
${StaffScheduleFragmentDoc}
${SessionPageFragmentDoc}`;

  @Injectable({
    providedIn: 'root'
  })
  export class GetExamSessionResultsGQL extends Apollo.Query<GetExamSessionResultsQuery, GetExamSessionResultsQueryVariables> {
    override document = GetExamSessionResultsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetExamSessionsDocument = gql`
    query GetExamSessions($after: String) {
  examSessions(first: 20, after: $after) {
    nodes {
      id
      name
      title
      createdAtUtc
      rosterLockedAtUtc
    }
    totalCount
    pageInfo {
      hasNextPage
      endCursor
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetExamSessionsGQL extends Apollo.Query<GetExamSessionsQuery, GetExamSessionsQueryVariables> {
    override document = GetExamSessionsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const ExamSessionsInvalidatedDocument = gql`
    subscription ExamSessionsInvalidated {
  refTestsUpdated {
    __typename
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class ExamSessionsInvalidatedGQL extends Apollo.Subscription<ExamSessionsInvalidatedSubscription, ExamSessionsInvalidatedSubscriptionVariables> {
    override document = ExamSessionsInvalidatedDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const PreviewExamSessionPublicationDocument = gql`
    query PreviewExamSessionPublication($id: UUID!, $action: ReleaseAction!, $first: Int! = 20, $offset: Int! = 0, $fingerprint: String) {
  previewExamSessionPublication(
    id: $id
    action: $action
    first: $first
    offset: $offset
    fingerprint: $fingerprint
  ) {
    fingerprint
    expiresAtUtc
    cycle
    closed
    eligible
    alreadyReleased
    excluded
    blocked
    scores
    reviews
    scoreEmails
    reviewEmails
    implicitReview
    totalCount
    rows {
      fullName
      completed
      previouslyScored
      previouslyReviewed
      releasesScore
      releasesReview
      reason
      notification
      needsReview
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class PreviewExamSessionPublicationGQL extends Apollo.Query<PreviewExamSessionPublicationQuery, PreviewExamSessionPublicationQueryVariables> {
    override document = PreviewExamSessionPublicationDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const PublishExamSessionResultsDocument = gql`
    mutation PublishExamSessionResults($input: PublishExamSessionResultsInput!) {
  publishExamSessionResults(input: $input) {
    publicationConfirmation {
      scoresReleased
      reviewsReleased
      notifications
      replayed
      refreshFailed
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class PublishExamSessionResultsGQL extends Apollo.Mutation<PublishExamSessionResultsMutation, PublishExamSessionResultsMutationVariables> {
    override document = PublishExamSessionResultsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RescheduleExamSessionDocument = gql`
    mutation RescheduleExamSession($input: RescheduleExamSessionInput!) {
  rescheduleExamSession(input: $input) {
    scheduleChangePayload {
      ...ScheduleChange
    }
  }
}
    ${ScheduleChangeFragmentDoc}
${StaffScheduleFragmentDoc}`;

  @Injectable({
    providedIn: 'root'
  })
  export class RescheduleExamSessionGQL extends Apollo.Mutation<RescheduleExamSessionMutation, RescheduleExamSessionMutationVariables> {
    override document = RescheduleExamSessionDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RetryExamSessionEntriesDocument = gql`
    mutation RetryExamSessionEntries($input: RetryExamSessionEntriesInput!) {
  retryExamSessionEntries(input: $input) {
    examSessionReceipt {
      ...SubmissionReceipt
    }
  }
}
    ${SubmissionReceiptFragmentDoc}`;

  @Injectable({
    providedIn: 'root'
  })
  export class RetryExamSessionEntriesGQL extends Apollo.Mutation<RetryExamSessionEntriesMutation, RetryExamSessionEntriesMutationVariables> {
    override document = RetryExamSessionEntriesDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const AddParticipantGroupMemberDocument = gql`
    mutation AddParticipantGroupMember($input: AddParticipantGroupMemberInput!) {
  addParticipantGroupMember(input: $input) {
    id
    version
    errorCode
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class AddParticipantGroupMemberGQL extends Apollo.Mutation<AddParticipantGroupMemberMutation, AddParticipantGroupMemberMutationVariables> {
    override document = AddParticipantGroupMemberDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const CorrectParticipantGroupMemberDocument = gql`
    mutation CorrectParticipantGroupMember($input: CorrectParticipantGroupMemberInput!) {
  correctParticipantGroupMember(input: $input) {
    id
    version
    errorCode
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class CorrectParticipantGroupMemberGQL extends Apollo.Mutation<CorrectParticipantGroupMemberMutation, CorrectParticipantGroupMemberMutationVariables> {
    override document = CorrectParticipantGroupMemberDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const CreateParticipantGroupDocument = gql`
    mutation CreateParticipantGroup($input: CreateParticipantGroupInput!) {
  createParticipantGroup(input: $input) {
    id
    version
    errorCode
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class CreateParticipantGroupGQL extends Apollo.Mutation<CreateParticipantGroupMutation, CreateParticipantGroupMutationVariables> {
    override document = CreateParticipantGroupDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const CreateRefTestsFromGroupsDocument = gql`
    mutation CreateRefTestsFromGroups($input: CreateRefTestsInput!) {
  createRefTests(input: $input) {
    createRefTestsResult {
      totalRequested
      successfullyCreated
      failed
      errors {
        inputIndex
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class CreateRefTestsFromGroupsGQL extends Apollo.Mutation<CreateRefTestsFromGroupsMutation, CreateRefTestsFromGroupsMutationVariables> {
    override document = CreateRefTestsFromGroupsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetParticipantGroupMembersDocument = gql`
    query GetParticipantGroupMembers($purpose: ParticipantGroupPurpose!, $groupId: UUID!, $expectedVersion: String!, $offset: Int!, $limit: Int!) {
  participantGroupMembers(
    purpose: $purpose
    groupId: $groupId
    expectedVersion: $expectedVersion
    offset: $offset
    limit: $limit
  ) {
    items {
      id
      version
      firstName
      lastName
      email
      confirmedAtUtc
      expiresAtUtc
    }
    hasMore
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetParticipantGroupMembersGQL extends Apollo.Query<GetParticipantGroupMembersQuery, GetParticipantGroupMembersQueryVariables> {
    override document = GetParticipantGroupMembersDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetParticipantGroupsDocument = gql`
    query GetParticipantGroups($purpose: ParticipantGroupPurpose!, $search: String, $offset: Int!, $limit: Int!) {
  participantGroups(
    purpose: $purpose
    search: $search
    offset: $offset
    limit: $limit
  ) {
    items {
      id
      name
      version
      count
    }
    hasMore
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetParticipantGroupsGQL extends Apollo.Query<GetParticipantGroupsQuery, GetParticipantGroupsQueryVariables> {
    override document = GetParticipantGroupsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RemoveParticipantGroupMemberDocument = gql`
    mutation RemoveParticipantGroupMember($input: RemoveParticipantGroupMemberInput!) {
  removeParticipantGroupMember(input: $input) {
    id
    version
    errorCode
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RemoveParticipantGroupMemberGQL extends Apollo.Mutation<RemoveParticipantGroupMemberMutation, RemoveParticipantGroupMemberMutationVariables> {
    override document = RemoveParticipantGroupMemberDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RenameParticipantGroupDocument = gql`
    mutation RenameParticipantGroup($input: RenameParticipantGroupInput!) {
  renameParticipantGroup(input: $input) {
    id
    version
    errorCode
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RenameParticipantGroupGQL extends Apollo.Mutation<RenameParticipantGroupMutation, RenameParticipantGroupMutationVariables> {
    override document = RenameParticipantGroupDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RenewParticipantGroupMemberDocument = gql`
    mutation RenewParticipantGroupMember($input: RenewParticipantGroupMemberInput!) {
  renewParticipantGroupMember(input: $input) {
    id
    version
    errorCode
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RenewParticipantGroupMemberGQL extends Apollo.Mutation<RenewParticipantGroupMemberMutation, RenewParticipantGroupMemberMutationVariables> {
    override document = RenewParticipantGroupMemberDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RetireParticipantGroupDocument = gql`
    mutation RetireParticipantGroup($input: RetireParticipantGroupInput!) {
  retireParticipantGroup(input: $input) {
    id
    version
    errorCode
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RetireParticipantGroupGQL extends Apollo.Mutation<RetireParticipantGroupMutation, RetireParticipantGroupMutationVariables> {
    override document = RetireParticipantGroupDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const ApplyMailboxReviewDocument = gql`
    mutation ApplyMailboxReview($input: ApplyMailboxReviewInput!) {
  applyMailboxReview(input: $input) {
    errorCode
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class ApplyMailboxReviewGQL extends Apollo.Mutation<ApplyMailboxReviewMutation, ApplyMailboxReviewMutationVariables> {
    override document = ApplyMailboxReviewDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const PreviewMailboxReviewDocument = gql`
    mutation PreviewMailboxReview($input: PreviewMailboxReviewInput!) {
  previewMailboxReview(input: $input) {
    availableActions
    raisedAtUtc
    reviewDueAtUtc
    interruption
    receivedAtUtc
    confirmation
    errorCode
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class PreviewMailboxReviewGQL extends Apollo.Mutation<PreviewMailboxReviewMutation, PreviewMailboxReviewMutationVariables> {
    override document = PreviewMailboxReviewDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const CreateRefTestTemplateDocument = gql`
    mutation CreateRefTestTemplate($input: CreateRefTestTemplateInput!) {
  createRefTestTemplate(input: $input) {
    id
    version
    errorCode
    problems {
      field
      code
      position
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class CreateRefTestTemplateGQL extends Apollo.Mutation<CreateRefTestTemplateMutation, CreateRefTestTemplateMutationVariables> {
    override document = CreateRefTestTemplateDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetRefTestTemplatesDocument = gql`
    query GetRefTestTemplates($inSession: Boolean!, $search: String, $offset: Int!, $limit: Int!) {
  refTestTemplates(
    inSession: $inSession
    search: $search
    offset: $offset
    limit: $limit
  ) {
    items {
      id
      name
      version
    }
    hasMore
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetRefTestTemplatesGQL extends Apollo.Query<GetRefTestTemplatesQuery, GetRefTestTemplatesQueryVariables> {
    override document = GetRefTestTemplatesDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const PreviewRefTestTemplateDocument = gql`
    query PreviewRefTestTemplate($id: UUID!, $expectedVersion: String!, $inSession: Boolean!) {
  previewRefTestTemplate(
    id: $id
    expectedVersion: $expectedVersion
    inSession: $inSession
  ) {
    id
    name
    version
    defaults {
      marker
      validitySeconds
      scoring {
        passingPercentage
        correct
        inCorrect
        notAnswered
        negativeScore
        penalizeGuessingStrategy
      }
      publication {
        revision
        score
        review
        scoreModes
        reviewModes
      }
    }
    selection
    numberOfQuestions
    specificQuestionNumbers
    maxTimeInMinutes
    invitationMode
    sendAutomatedResults
    inheritScoring
    scoringOverride {
      passingPercentage
      inCorrect
      notAnswered
      negativeScore
      penalizeGuessingStrategy
    }
    inheritPublication
    publicationOverride {
      score
      review
    }
    problems {
      field
      code
      position
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class PreviewRefTestTemplateGQL extends Apollo.Query<PreviewRefTestTemplateQuery, PreviewRefTestTemplateQueryVariables> {
    override document = PreviewRefTestTemplateDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RetireRefTestTemplateDocument = gql`
    mutation RetireRefTestTemplate($input: RetireRefTestTemplateInput!) {
  retireRefTestTemplate(input: $input) {
    id
    version
    errorCode
    problems {
      field
      code
      position
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RetireRefTestTemplateGQL extends Apollo.Mutation<RetireRefTestTemplateMutation, RetireRefTestTemplateMutationVariables> {
    override document = RetireRefTestTemplateDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const UpdateRefTestTemplateDocument = gql`
    mutation UpdateRefTestTemplate($input: UpdateRefTestTemplateInput!) {
  updateRefTestTemplate(input: $input) {
    id
    version
    errorCode
    problems {
      field
      code
      position
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class UpdateRefTestTemplateGQL extends Apollo.Mutation<UpdateRefTestTemplateMutation, UpdateRefTestTemplateMutationVariables> {
    override document = UpdateRefTestTemplateDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const AcceptPrivacyNoticeDocument = gql`
    mutation AcceptPrivacyNotice($input: AcceptPrivacyNoticeInput!) {
  acceptPrivacyNotice(input: $input) {
    participantRefTest {
      id
      noticeReceiptId
    }
    errors {
      __typename
      ... on PrivacyNoticeChangedError {
        __typename
      }
      ... on PrivacyNoticeUnavailableError {
        __typename
      }
      ... on RefTestNotFoundError {
        message
      }
      ... on RefTestValidationError {
        message
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class AcceptPrivacyNoticeGQL extends Apollo.Mutation<AcceptPrivacyNoticeMutation, AcceptPrivacyNoticeMutationVariables> {
    override document = AcceptPrivacyNoticeDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const CompleteRefTestDocument = gql`
    mutation CompleteRefTest($input: CompleteRefTestInput!, $includePublication: Boolean! = true) {
  completeRefTest(input: $input) {
    participantRefTest {
      id
      scoreAvailability @include(if: $includePublication)
      reviewAvailability @include(if: $includePublication)
      questionScore
      questionTotal
      answerScore
      answerTotal
      percentage
      scoringOutcome
      passingPercentage
      sendResultsAutomatically
      resultsSent
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class CompleteRefTestGQL extends Apollo.Mutation<CompleteRefTestMutation, CompleteRefTestMutationVariables> {
    override document = CompleteRefTestDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const ConfirmPersonalDataExportDocument = gql`
    mutation ConfirmPersonalDataExport($input: ConfirmPersonalDataExportInput!) {
  confirmPersonalDataExport(input: $input) {
    personalDataExportConfirmationResult {
      confirmed
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class ConfirmPersonalDataExportGQL extends Apollo.Mutation<ConfirmPersonalDataExportMutation, ConfirmPersonalDataExportMutationVariables> {
    override document = ConfirmPersonalDataExportDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const ConfirmPrivacyWithdrawalDocument = gql`
    mutation ConfirmPrivacyWithdrawal($input: ConfirmPrivacyWithdrawalInput!) {
  confirmPrivacyWithdrawal(input: $input) {
    privacyWithdrawalConfirmationResult {
      accepted
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class ConfirmPrivacyWithdrawalGQL extends Apollo.Mutation<ConfirmPrivacyWithdrawalMutation, ConfirmPrivacyWithdrawalMutationVariables> {
    override document = ConfirmPrivacyWithdrawalDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const CreateRefTestSessionDocument = gql`
    mutation CreateRefTestSession($input: CreateRefTestSessionInput!) {
  createRefTestSession(input: $input) {
    participantSessionDto {
      sessionToken
    }
    errors {
      __typename
      ... on PrivacyNoticeChangedError {
        __typename
      }
      ... on PrivacyNoticeUnavailableError {
        __typename
      }
      ... on RefTestNotFoundError {
        message
      }
      ... on RefTestValidationError {
        message
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class CreateRefTestSessionGQL extends Apollo.Mutation<CreateRefTestSessionMutation, CreateRefTestSessionMutationVariables> {
    override document = CreateRefTestSessionDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RequestPersonalDataExportDocument = gql`
    mutation RequestPersonalDataExport($input: RequestPersonalDataExportInput!) {
  requestPersonalDataExport(input: $input) {
    personalDataExportRequestAcknowledgement {
      acknowledged
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RequestPersonalDataExportGQL extends Apollo.Mutation<RequestPersonalDataExportMutation, RequestPersonalDataExportMutationVariables> {
    override document = RequestPersonalDataExportDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RequestPrivacyWithdrawalDocument = gql`
    mutation RequestPrivacyWithdrawal($input: RequestPrivacyWithdrawalInput!) {
  requestPrivacyWithdrawal(input: $input) {
    privacyWithdrawalRequestAcknowledgement {
      acknowledged
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RequestPrivacyWithdrawalGQL extends Apollo.Mutation<RequestPrivacyWithdrawalMutation, RequestPrivacyWithdrawalMutationVariables> {
    override document = RequestPrivacyWithdrawalDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const SaveRefTestProgressDocument = gql`
    mutation SaveRefTestProgress($input: SaveRefTestProgressInput!) {
  saveRefTestProgress(input: $input) {
    participantRefTest {
      id
      currentQuestionIndex
      selectedAnswerIds
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class SaveRefTestProgressGQL extends Apollo.Mutation<SaveRefTestProgressMutation, SaveRefTestProgressMutationVariables> {
    override document = SaveRefTestProgressDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const StartRefTestDocument = gql`
    mutation StartRefTest($input: StartRefTestInput!) {
  startRefTest(input: $input) {
    participantRefTest {
      id
      startedAt
      status
      availability
      serverTimeUtc
      opensAtUtc
      startBeforeUtc
      timeZoneId
      maxTimeInMinutes
      currentQuestionIndex
      selectedAnswerIds
      questions {
        id
        phrase
        answers {
          id
          phrase
        }
      }
    }
    errors {
      __typename
      ... on PrivacyNoticeChangedError {
        __typename
      }
      ... on PrivacyNoticeUnavailableError {
        __typename
      }
      ... on RefTestNotFoundError {
        message
      }
      ... on RefTestExpiredError {
        message
      }
      ... on InvalidRefTestStatusError {
        message
      }
      ... on RefTestValidationError {
        message
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class StartRefTestGQL extends Apollo.Mutation<StartRefTestMutation, StartRefTestMutationVariables> {
    override document = StartRefTestDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const WithdrawConsentDocument = gql`
    mutation WithdrawConsent($input: WithdrawConsentInput!) {
  withdrawConsent(input: $input) {
    boolean
    errors {
      __typename
      ... on RefTestNotFoundError {
        message
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class WithdrawConsentGQL extends Apollo.Mutation<WithdrawConsentMutation, WithdrawConsentMutationVariables> {
    override document = WithdrawConsentDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetPrivacyNoticeDocument = gql`
    query GetPrivacyNotice($revision: String, $language: String) {
  privacyNotice(revision: $revision, language: $language) {
    controllerName
    controllerAddress
    contactEmail
    noticeVersion
    noticeEffectiveDate
    retentionYears
    revision
    currentRevision
    superseded
    format
    serverTimeUtc
    refreshAtUtc
    document {
      language
      consent
      linkLabel
      title
      updated
      sections {
        key
        title
        paragraphs
        linkLabel
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetPrivacyNoticeGQL extends Apollo.Query<GetPrivacyNoticeQuery, GetPrivacyNoticeQueryVariables> {
    override document = GetPrivacyNoticeDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetRefTestByTokenDocument = gql`
    query GetRefTestByToken($token: String!, $includePublication: Boolean! = true, $includeNotice: Boolean! = false) {
  refTestByToken(token: $token) {
    __typename
    ... on ParticipantRefTest {
      id
      noticeOfferRevision @include(if: $includeNotice)
      name
      email
      numberOfQuestions
      maxTimeInMinutes
      resultsSent
      status
      availability
      scoreAvailability @include(if: $includePublication)
      reviewAvailability @include(if: $includePublication)
      serverTimeUtc
      opensAtUtc
      startBeforeUtc
      timeZoneId
      startedAt
      currentQuestionIndex
      selectedAnswerIds
      questionScore
      questionTotal
      answerScore
      answerTotal
      percentage
      scoringOutcome
      passingPercentage
      sendResultsAutomatically
      questions {
        id
        number
        phrase
        answers {
          id
          number
          phrase
          isCorrect
        }
      }
    }
    ... on RefTestNotFoundError {
      message
    }
    ... on RefTestExpiredError {
      message
    }
    ... on InvalidRefTestStatusError {
      message
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetRefTestByTokenGQL extends Apollo.Query<GetRefTestByTokenQuery, GetRefTestByTokenQueryVariables> {
    override document = GetRefTestByTokenDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetResultsEmailDelayMinutesDocument = gql`
    query getResultsEmailDelayMinutes {
  resultsEmailDelayMinutes
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetResultsEmailDelayMinutesGQL extends Apollo.Query<GetResultsEmailDelayMinutesQuery, GetResultsEmailDelayMinutesQueryVariables> {
    override document = GetResultsEmailDelayMinutesDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetScoreConfigurationDocument = gql`
    query GetScoreConfiguration {
  scoreConfiguration {
    passingPercentage
    correct
    inCorrect
    notAnswered
    negativeScore
    penalizeGuessingStrategy
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetScoreConfigurationGQL extends Apollo.Query<GetScoreConfigurationQuery, GetScoreConfigurationQueryVariables> {
    override document = GetScoreConfigurationDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RefTestSessionLockDocument = gql`
    subscription RefTestSessionLock($token: String!, $sessionId: String!) {
  refTestSessionLock(token: $token, sessionId: $sessionId) {
    status
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RefTestSessionLockGQL extends Apollo.Subscription<RefTestSessionLockSubscription, RefTestSessionLockSubscriptionVariables> {
    override document = RefTestSessionLockDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RefTestTimeExtendedDocument = gql`
    subscription RefTestTimeExtended($token: String!) {
  refTestTimeExtended(token: $token) {
    id
    newMaxTimeInMinutes
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RefTestTimeExtendedGQL extends Apollo.Subscription<RefTestTimeExtendedSubscription, RefTestTimeExtendedSubscriptionVariables> {
    override document = RefTestTimeExtendedDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const ApproveRefTestsDocument = gql`
    mutation ApproveRefTests($input: ApproveRefTestsInput!) {
  approveRefTests(input: $input) {
    approveRefTestsResult {
      totalRequested
      successfullyApproved
      failed
      approvedRefTests {
        id
        status
        createdAt
        invitationSent
      }
      errors {
        refTestId
        errorCode
        errorMessage
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class ApproveRefTestsGQL extends Apollo.Mutation<ApproveRefTestsMutation, ApproveRefTestsMutationVariables> {
    override document = ApproveRefTestsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const CreateRefTestsDocument = gql`
    mutation CreateRefTests($input: CreateRefTestsInput!) {
  createRefTests(input: $input) {
    createRefTestsResult {
      totalRequested
      successfullyCreated
      failed
      errors {
        user {
          firstName
          lastName
          email
        }
        errorMessage
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class CreateRefTestsGQL extends Apollo.Mutation<CreateRefTestsMutation, CreateRefTestsMutationVariables> {
    override document = CreateRefTestsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const DeleteRefTestsDocument = gql`
    mutation DeleteRefTests($input: DeleteRefTestsInput!) {
  deleteRefTests(input: $input) {
    deleteRefTestsResult {
      totalRequested
      successfullyDeleted
      failed
      deletedRefTests {
        id
        status
      }
      errors {
        refTestId
        errorMessage
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class DeleteRefTestsGQL extends Apollo.Mutation<DeleteRefTestsMutation, DeleteRefTestsMutationVariables> {
    override document = DeleteRefTestsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const ExtendRefTestTimeDocument = gql`
    mutation ExtendRefTestTime($input: ExtendRefTestTimeInput!) {
  extendRefTestTime(input: $input) {
    refTest {
      id
      maxTimeInMinutes
    }
    errors {
      ... on RefTestNotFoundError {
        message
      }
      ... on InvalidRefTestStatusError {
        message
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class ExtendRefTestTimeGQL extends Apollo.Mutation<ExtendRefTestTimeMutation, ExtendRefTestTimeMutationVariables> {
    override document = ExtendRefTestTimeDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const PublishRefTestResultsDocument = gql`
    mutation PublishRefTestResults($input: PublishRefTestResultsInput!) {
  publishRefTestResults(input: $input) {
    publicationConfirmation {
      scoresReleased
      reviewsReleased
      notifications
      replayed
      refreshFailed
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class PublishRefTestResultsGQL extends Apollo.Mutation<PublishRefTestResultsMutation, PublishRefTestResultsMutationVariables> {
    override document = PublishRefTestResultsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RegenerateRefTestTokenDocument = gql`
    mutation RegenerateRefTestToken($input: RegenerateRefTestTokenInput!) {
  regenerateRefTestToken(input: $input) {
    refTest {
      id
    }
    errors {
      ... on RefTestNotFoundError {
        message
      }
      ... on InvalidRefTestStatusError {
        message
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RegenerateRefTestTokenGQL extends Apollo.Mutation<RegenerateRefTestTokenMutation, RegenerateRefTestTokenMutationVariables> {
    override document = RegenerateRefTestTokenDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RejectRefTestsDocument = gql`
    mutation RejectRefTests($input: RejectRefTestsInput!) {
  rejectRefTests(input: $input) {
    rejectRefTestsResult {
      totalRequested
      successfullyRejected
      failed
      rejectedRefTests {
        id
        status
        rejectionReason
      }
      errors {
        refTestId
        errorMessage
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RejectRefTestsGQL extends Apollo.Mutation<RejectRefTestsMutation, RejectRefTestsMutationVariables> {
    override document = RejectRefTestsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RescheduleRefTestDocument = gql`
    mutation RescheduleRefTest($input: RescheduleRefTestInput!) {
  rescheduleRefTest(input: $input) {
    scheduleChangePayload {
      ...ScheduleChange
    }
  }
}
    ${ScheduleChangeFragmentDoc}
${StaffScheduleFragmentDoc}`;

  @Injectable({
    providedIn: 'root'
  })
  export class RescheduleRefTestGQL extends Apollo.Mutation<RescheduleRefTestMutation, RescheduleRefTestMutationVariables> {
    override document = RescheduleRefTestDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const ResetRefTestsDocument = gql`
    mutation ResetRefTests($input: ResetRefTestsInput!, $includeResults: Boolean! = false) {
  resetRefTests(input: $input) {
    resetRefTestsResult {
      totalRequested
      successfullyReset
      failed
      resetRefTests {
        id
        status
        createdAt
        invitationSent
        resultsSent @include(if: $includeResults)
        startedAt
        completedAt
        questionScore @include(if: $includeResults)
        answerScore @include(if: $includeResults)
        questionTotal @include(if: $includeResults)
        answerTotal @include(if: $includeResults)
        percentage @include(if: $includeResults)
      }
      errors {
        refTestId
        errorCode
        reopeningFingerprint
        answerKeyExposed
        errorMessage
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class ResetRefTestsGQL extends Apollo.Mutation<ResetRefTestsMutation, ResetRefTestsMutationVariables> {
    override document = ResetRefTestsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const ReviveRefTestsDocument = gql`
    mutation ReviveRefTests($input: ReviveRefTestsInput!) {
  reviveRefTests(input: $input) {
    reviveRefTestsResult {
      totalRequested
      successfullyRevived
      failed
      revivedRefTests {
        id
        status
        createdAt
        invitationSent
      }
      errors {
        refTestId
        errorCode
        reopeningFingerprint
        answerKeyExposed
        errorMessage
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class ReviveRefTestsGQL extends Apollo.Mutation<ReviveRefTestsMutation, ReviveRefTestsMutationVariables> {
    override document = ReviveRefTestsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const SendRefTestInvitationsDocument = gql`
    mutation SendRefTestInvitations($input: SendInvitationsInput!) {
  sendInvitations(input: $input) {
    sendInvitationsResult {
      totalRequested
      successfullySent
      failed
      sentRefTests {
        id
        invitationSent
      }
      errors {
        refTestId
        user {
          firstName
          lastName
          email
        }
        errorMessage
        errorCode
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class SendRefTestInvitationsGQL extends Apollo.Mutation<SendRefTestInvitationsMutation, SendRefTestInvitationsMutationVariables> {
    override document = SendRefTestInvitationsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const SendReportDocument = gql`
    mutation sendReport($input: SendReportInput!) {
  sendReport(input: $input) {
    sendReportResult {
      success
      message
      errorCode
      refTestCount
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class SendReportGQL extends Apollo.Mutation<SendReportMutation, SendReportMutationVariables> {
    override document = SendReportDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const SendRefTestResultsDocument = gql`
    mutation SendRefTestResults($input: SendResultsInput!) {
  sendResults(input: $input) {
    sendResultsResult {
      totalRequested
      successfullySent
      failed
      sentRefTests {
        id
        resultsSent
      }
      errors {
        refTestId
        user {
          firstName
          lastName
          email
        }
        errorMessage
        errorCode
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class SendRefTestResultsGQL extends Apollo.Mutation<SendRefTestResultsMutation, SendRefTestResultsMutationVariables> {
    override document = SendRefTestResultsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const UpdateRefTestConfigurationDocument = gql`
    mutation UpdateRefTestConfiguration($input: UpdateRefTestConfigurationInput!) {
  updateRefTestConfiguration(input: $input) {
    refTest {
      id
      title {
        id
        value
      }
      numberOfQuestions
      maxTimeInMinutes
    }
    errors {
      ... on RefTestNotFoundError {
        message
      }
      ... on InvalidRefTestStatusError {
        message
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class UpdateRefTestConfigurationGQL extends Apollo.Mutation<UpdateRefTestConfigurationMutation, UpdateRefTestConfigurationMutationVariables> {
    override document = UpdateRefTestConfigurationDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const UpdateRefTestDetailsDocument = gql`
    mutation UpdateRefTestDetails($input: UpdateRefTestDetailsInput!) {
  updateRefTestDetails(input: $input) {
    refTest {
      id
      recipientCorrectionOutcome
    }
    errors {
      __typename
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class UpdateRefTestDetailsGQL extends Apollo.Mutation<UpdateRefTestDetailsMutation, UpdateRefTestDetailsMutationVariables> {
    override document = UpdateRefTestDetailsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const UpdateRefTestNotificationSettingsDocument = gql`
    mutation UpdateRefTestNotificationSettings($input: UpdateRefTestNotificationSettingsInput!) {
  updateRefTestNotificationSettings(input: $input) {
    refTest {
      id
      sendInvitationsAutomatically
      sendResultsAutomatically
    }
    errors {
      ... on RefTestNotFoundError {
        message
      }
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class UpdateRefTestNotificationSettingsGQL extends Apollo.Mutation<UpdateRefTestNotificationSettingsMutation, UpdateRefTestNotificationSettingsMutationVariables> {
    override document = UpdateRefTestNotificationSettingsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetEnabledLanguagesDocument = gql`
    query GetEnabledLanguages {
  enabledLanguages
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetEnabledLanguagesGQL extends Apollo.Query<GetEnabledLanguagesQuery, GetEnabledLanguagesQueryVariables> {
    override document = GetEnabledLanguagesDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetExamCreationDefaultsDocument = gql`
    query GetExamCreationDefaults($inSession: Boolean!) {
  examCreationDefaults(inSession: $inSession) {
    marker
    validitySeconds
    scoring {
      passingPercentage
      correct
      inCorrect
      notAnswered
      negativeScore
      penalizeGuessingStrategy
    }
    publication {
      revision
      score
      review
      scoreModes
      reviewModes
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetExamCreationDefaultsGQL extends Apollo.Query<GetExamCreationDefaultsQuery, GetExamCreationDefaultsQueryVariables> {
    override document = GetExamCreationDefaultsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetIdentityProviderDocument = gql`
    query GetIdentityProvider {
  identityProvider
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetIdentityProviderGQL extends Apollo.Query<GetIdentityProviderQuery, GetIdentityProviderQueryVariables> {
    override document = GetIdentityProviderDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetPublicationDefaultsDocument = gql`
    query GetPublicationDefaults($inSession: Boolean!) {
  publicationDefaults(inSession: $inSession) {
    score
    review
    revision
    scoreModes
    reviewModes
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetPublicationDefaultsGQL extends Apollo.Query<GetPublicationDefaultsQuery, GetPublicationDefaultsQueryVariables> {
    override document = GetPublicationDefaultsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetQuestionsByNumberDocument = gql`
    query GetQuestionsByNumber($numbers: [String!]!) {
  questionsByNumber(numbers: $numbers) {
    id
    number
    phrase
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetQuestionsByNumberGQL extends Apollo.Query<GetQuestionsByNumberQuery, GetQuestionsByNumberQueryVariables> {
    override document = GetQuestionsByNumberDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetRefTestByIdDocument = gql`
    query GetRefTestById($id: ID!, $skipQuestions: Boolean! = false, $includeScheduleAction: Boolean! = false) {
  refTest(id: $id) {
    __typename
    ... on RefTest {
      id
      title {
        id
        value
      }
      firstName
      lastName
      name
      email
      invitationSent
      resultsSent
      publication {
        policy {
          score
          review
          origin
          frozenAtUtc
          revision
        }
        examSessionId
        cycle
        closedAtUtc
        nextCheckUtc
        answerKeyExposed
        scorePublishedAtUtc
        reviewPublishedAtUtc
        scoreTrigger
        reviewTrigger
        scoreCycle
        reviewCycle
        scoreBlock
        reviewBlock
        needsReview
      }
      sendInvitationsAutomatically
      sendResultsAutomatically
      status
      numberOfQuestions
      maxTimeInMinutes
      scheduledAt
      version
      schedule {
        ...StaffSchedule
      }
      canReschedule @include(if: $includeScheduleAction)
      startedAt
      completedAt
      questionScore
      answerScore
      questionTotal
      answerTotal
      percentage
      scoringOutcome
      scoringPolicy {
        passingPercentage
        correct
        inCorrect
        notAnswered
        negativeScore
        penalizeGuessingStrategy
        origin
        frozenAtUtc
        version
      }
      selectedAnswerIds @skip(if: $skipQuestions)
      rejectionReason
      isAnonymized
      anonymizedAt
      questions(includeNumber: true, includeIsCorrect: true, randomAnswerOrder: false) @skip(if: $skipQuestions) {
        id
        number
        phrase
        answers {
          id
          number
          phrase
          isCorrect
        }
      }
      language
    }
    ... on RefTestNotFoundError {
      message
    }
  }
}
    ${StaffScheduleFragmentDoc}`;

  @Injectable({
    providedIn: 'root'
  })
  export class GetRefTestByIdGQL extends Apollo.Query<GetRefTestByIdQuery, GetRefTestByIdQueryVariables> {
    override document = GetRefTestByIdDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetRefTestEditabilityDocument = gql`
    query GetRefTestEditability($id: ID!) {
  refTest(id: $id) {
    __typename
    ... on RefTest {
      id
      canEditParticipantDetails
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetRefTestEditabilityGQL extends Apollo.Query<GetRefTestEditabilityQuery, GetRefTestEditabilityQueryVariables> {
    override document = GetRefTestEditabilityDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetRefTestsAllCountsDocument = gql`
    query GetRefTestsAllCounts($allWhere: RefTestFilterInput, $pendingWhere: RefTestFilterInput, $inProgressWhere: RefTestFilterInput, $completedWhere: RefTestFilterInput, $expiredWhere: RefTestFilterInput, $pendingApprovalWhere: RefTestFilterInput, $rejectedWhere: RefTestFilterInput) {
  all: refTests(first: 0, where: $allWhere) {
    totalCount
  }
  pending: refTests(first: 0, where: $pendingWhere) {
    totalCount
  }
  inProgress: refTests(first: 0, where: $inProgressWhere) {
    totalCount
  }
  completed: refTests(first: 0, where: $completedWhere) {
    totalCount
  }
  expired: refTests(first: 0, where: $expiredWhere) {
    totalCount
  }
  pendingApproval: refTests(first: 0, where: $pendingApprovalWhere) {
    totalCount
  }
  rejected: refTests(first: 0, where: $rejectedWhere) {
    totalCount
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetRefTestsAllCountsGQL extends Apollo.Query<GetRefTestsAllCountsQuery, GetRefTestsAllCountsQueryVariables> {
    override document = GetRefTestsAllCountsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetRefTestsDocument = gql`
    query GetRefTests($includeResults: Boolean! = false, $first: Int, $after: String, $where: RefTestFilterInput, $order: [RefTestSortInput!]) {
  refTests(first: $first, after: $after, where: $where, order: $order) {
    edges {
      cursor
      node {
        id
        title {
          id
          value
        }
        firstName
        lastName
        name
        email
        invitationSent
        resultsSent @include(if: $includeResults)
        sendInvitationsAutomatically
        sendResultsAutomatically
        status
        createdAt
        numberOfQuestions
        maxTimeInMinutes
        scheduledAt
        schedule {
          ...StaffSchedule
        }
        startedAt
        completedAt
        questionScore @include(if: $includeResults)
        answerScore @include(if: $includeResults)
        questionTotal @include(if: $includeResults)
        answerTotal @include(if: $includeResults)
        percentage @include(if: $includeResults)
        scoringOutcome @include(if: $includeResults)
        scoringPolicy @include(if: $includeResults) {
          passingPercentage
        }
        language @include(if: $includeResults)
        rejectionReason @include(if: $includeResults)
        isAnonymized @include(if: $includeResults)
      }
    }
    pageInfo {
      hasNextPage
      endCursor
    }
    totalCount
  }
}
    ${StaffScheduleFragmentDoc}`;

  @Injectable({
    providedIn: 'root'
  })
  export class GetRefTestsGQL extends Apollo.Query<GetRefTestsQuery, GetRefTestsQueryVariables> {
    override document = GetRefTestsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetRefTestTitlesDocument = gql`
    query GetRefTestTitles($first: Int!, $after: String, $where: RefTestTitleFilterInput, $order: [RefTestTitleSortInput!]) {
  refTestTitles(first: $first, after: $after, where: $where, order: $order) {
    edges {
      cursor
      node {
        id
        value
      }
    }
    pageInfo {
      hasNextPage
      endCursor
    }
    totalCount
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetRefTestTitlesGQL extends Apollo.Query<GetRefTestTitlesQuery, GetRefTestTitlesQueryVariables> {
    override document = GetRefTestTitlesDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const PreviewRefTestPublicationDocument = gql`
    query PreviewRefTestPublication($id: ID!, $action: ReleaseAction!, $first: Int! = 20, $offset: Int! = 0, $fingerprint: String) {
  previewRefTestPublication(
    id: $id
    action: $action
    first: $first
    offset: $offset
    fingerprint: $fingerprint
  ) {
    fingerprint
    expiresAtUtc
    cycle
    closed
    eligible
    alreadyReleased
    excluded
    blocked
    scores
    reviews
    scoreEmails
    reviewEmails
    implicitReview
    totalCount
    rows {
      fullName
      completed
      previouslyScored
      previouslyReviewed
      releasesScore
      releasesReview
      reason
      notification
      needsReview
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class PreviewRefTestPublicationGQL extends Apollo.Query<PreviewRefTestPublicationQuery, PreviewRefTestPublicationQueryVariables> {
    override document = PreviewRefTestPublicationDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const SearchQuestionsByNumberDocument = gql`
    query SearchQuestionsByNumber($number: String) {
  searchQuestionsByNumber(number: $number) {
    id
    number
    phrase
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class SearchQuestionsByNumberGQL extends Apollo.Query<SearchQuestionsByNumberQuery, SearchQuestionsByNumberQueryVariables> {
    override document = SearchQuestionsByNumberDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RefTestUpdatedDocument = gql`
    subscription RefTestUpdated($id: ID!) {
  refTestUpdated(id: $id) {
    __typename
    ... on RefTestRescheduled {
      id
    }
    ... on RefTestStarted {
      id
      status
      startedAt
    }
    ... on RefTestCompleted {
      id
      status
      completedAt
    }
    ... on RefTestExpired {
      id
      status
    }
    ... on RefTestInvitationSent {
      id
    }
    ... on RefTestResultSent {
      id
    }
    ... on RefTestDeleted {
      id
    }
    ... on RefTestAnonymized {
      id
      status
      name
      email
    }
    ... on RefTestReset {
      id
      oldStatus
      status
      resetType
      createdAt
      invitationSent
    }
    ... on RefTestRevived {
      id
      status
      createdAt
      invitationSent
    }
    ... on RefTestCreated {
      id
      firstName
      lastName
      createdAt
      scheduledAt
    }
    ... on RefTestApproved {
      id
      oldStatus
      status
      approvedAt
      createdAt
    }
    ... on RefTestRejected {
      id
      status
      reason
      rejectedAt
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RefTestUpdatedGQL extends Apollo.Subscription<RefTestUpdatedSubscription, RefTestUpdatedSubscriptionVariables> {
    override document = RefTestUpdatedDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const RefTestsUpdatedDocument = gql`
    subscription RefTestsUpdated($includeResults: Boolean! = false) {
  refTestsUpdated {
    __typename
    ... on RefTestRescheduled {
      id
    }
    ... on ExamSessionRescheduled {
      sessionId
    }
    ... on RefTestStarted {
      id
      status
      startedAt
    }
    ... on RefTestCompleted {
      id
      status
      completedAt
    }
    ... on RefTestExpired {
      id
      status
    }
    ... on RefTestInvitationSent {
      id
    }
    ... on RefTestResultSent {
      id
    }
    ... on RefTestDeleted {
      id
      status
    }
    ... on RefTestAnonymized {
      id
      status
      name
      email
    }
    ... on RefTestReset {
      id
      oldStatus
      status
      resetType
      createdAt
      invitationSent
    }
    ... on RefTestRevived {
      id
      status
      createdAt
      invitationSent
    }
    ... on RefTestCreated {
      id
      name
      email
      titleId
      titleValue
      invitationSent
      resultsSent @include(if: $includeResults)
      sendInvitationsAutomatically
      sendResultsAutomatically
      status
      numberOfQuestions
      maxTimeInMinutes
      firstName
      lastName
      createdAt
      scheduledAt
    }
    ... on RefTestApproved {
      id
      oldStatus
      status
      approvedAt
      createdAt
    }
    ... on RefTestRejected {
      id
      status
      reason @include(if: $includeResults)
      rejectedAt
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class RefTestsUpdatedGQL extends Apollo.Subscription<RefTestsUpdatedSubscription, RefTestsUpdatedSubscriptionVariables> {
    override document = RefTestsUpdatedDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const ApplyApplicationSettingsDocument = gql`
    mutation ApplyApplicationSettings($input: ApplyApplicationSettingsInput!) {
  applyApplicationSettings(input: $input) {
    revision
    errorCode
    errorId
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class ApplyApplicationSettingsGQL extends Apollo.Mutation<ApplyApplicationSettingsMutation, ApplyApplicationSettingsMutationVariables> {
    override document = ApplyApplicationSettingsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const GetApplicationSettingsDocument = gql`
    query GetApplicationSettings {
  applicationSettings {
    revision
    requiredLanguage
    queues {
      observedAtUtc
      categories {
        id
        pending
        held
        processing
      }
    }
    entries {
      key
      group
      access
      consumer
      id
      kind
      minimum
      maximum
      unit
      impact
      source
      inheritedSource
      hasOverride
      feature {
        subgroup
        configured
        available
        requires
        anyOf
        blockedBy
        timing
        existing
        queue
        queueId
      }
      effective {
        number
        flag
        mode
        languages
      }
      inherited {
        number
        flag
        mode
        languages
      }
    }
    hosts {
      canEdit
      drift
      expected
      reporting
      workers
      appliedWorkers
      activeBatchSize
      activePollingIntervalSeconds
      pendingRestart
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class GetApplicationSettingsGQL extends Apollo.Query<GetApplicationSettingsQuery, GetApplicationSettingsQueryVariables> {
    override document = GetApplicationSettingsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }
export const PreviewApplicationSettingsDocument = gql`
    mutation PreviewApplicationSettings($input: PreviewApplicationSettingsInput!) {
  previewApplicationSettings(input: $input) {
    confirmation
    expiresAtUtc
    errorCode
    errorId
    queues {
      observedAtUtc
      categories {
        id
        pending
        held
        processing
      }
    }
    featureChanges {
      id
      direct
      before {
        subgroup
        configured
        available
        requires
        anyOf
        blockedBy
        timing
        existing
        queue
        queueId
      }
      after {
        subgroup
        configured
        available
        requires
        anyOf
        blockedBy
        timing
        existing
        queue
        queueId
      }
    }
    changes {
      id
      operation
      current {
        number
        flag
        mode
        languages
      }
      requested {
        number
        flag
        mode
        languages
      }
      projected {
        number
        flag
        mode
        languages
      }
      source
      impact
      consumer
      pinsInheritedValue
    }
  }
}
    `;

  @Injectable({
    providedIn: 'root'
  })
  export class PreviewApplicationSettingsGQL extends Apollo.Mutation<PreviewApplicationSettingsMutation, PreviewApplicationSettingsMutationVariables> {
    override document = PreviewApplicationSettingsDocument;
    
    constructor(apollo: Apollo.Apollo) {
      super(apollo);
    }
  }