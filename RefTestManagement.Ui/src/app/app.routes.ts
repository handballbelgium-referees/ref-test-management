import { Routes } from '@angular/router';
import { authGuard } from './auth/guards/auth-guard';
import { featureGuard } from './auth/guards/feature-guard';
import { permissionGuard } from './auth/guards/permission-guard';
import { ExamSessionAccess, Permissions } from './auth/models/permissions';
import { privacyConfirmationGuard } from './privacy/guards/privacy-confirmation.guard';
import {
  refTestInvitationFragmentGuard,
  refTestSessionGuard,
  refTestTakeGuard,
} from './ref-test/guards/ref-test-token.guard';
import { refTestGuard } from './ref-test/take/guards/can-deactivate-ref-test.guard';
import type { FeatureAction } from './services/feature-capabilities';

export interface StaffAccess {
  readonly permissions: readonly string[];
  readonly feature?: FeatureAction;
}

/** Activation and the mounted shell must enforce the same route requirements. */
function staff(access: StaffAccess, options: { child?: boolean; examSession?: boolean } = {}) {
  return {
    data: { staffAccess: access, ...(options.examSession ? { examSession: true } : {}) },
    canActivate: [
      ...(options.child ? [] : [authGuard]),
      ...access.permissions.map(permissionGuard),
      ...(access.feature ? [featureGuard(access.feature)] : []),
    ],
  };
}

export const routes: Routes = [
  {
    path: '',
    loadComponent: () => import('./home/home').then((m) => m.Home),
  },
  {
    path: 'privacy/export-request',
    pathMatch: 'full',
    loadComponent: () =>
      import('./privacy/components/personal-data-export/request/personal-data-export-request').then(
        (m) => m.PersonalDataExportRequest,
      ),
  },
  {
    path: 'privacy/export-confirmation',
    pathMatch: 'full',
    canActivate: [privacyConfirmationGuard],
    loadComponent: () =>
      import('./privacy/components/personal-data-export/confirmation/personal-data-export-confirmation').then(
        (m) => m.PersonalDataExportConfirmation,
      ),
  },
  {
    path: 'privacy/withdrawal-request',
    pathMatch: 'full',
    loadComponent: () =>
      import('./privacy/components/privacy-withdrawal/request/privacy-withdrawal-request').then(
        (m) => m.PrivacyWithdrawalRequest,
      ),
  },
  {
    path: 'privacy/withdrawal-confirmation',
    pathMatch: 'full',
    canActivate: [privacyConfirmationGuard],
    loadComponent: () =>
      import('./privacy/components/privacy-withdrawal/confirmation/privacy-withdrawal-confirmation').then(
        (m) => m.PrivacyWithdrawalConfirmation,
      ),
  },
  {
    path: 'privacy',
    loadComponent: () => import('./privacy/privacy-notice').then((m) => m.PrivacyNotice),
  },
  {
    path: 'cookies',
    loadComponent: () => import('./cookie-policy/cookie-policy').then((m) => m.CookiePolicy),
  },
  {
    path: 'exam-sessions',
    loadComponent: () =>
      import('./exam-sessions/exam-session-list').then((m) => m.ExamSessionList),
    ...staff({ permissions: ExamSessionAccess.directory }),
  },
  {
    path: 'exam-sessions/create',
    loadComponent: () =>
      import('./ref-tests/create/create-ref-tests').then((m) => m.CreateRefTests),
    ...staff({ permissions: ExamSessionAccess.create, feature: 'CreateSessions' }, { examSession: true }),
  },
  {
    path: 'exam-sessions/:id',
    loadComponent: () =>
      import('./exam-sessions/exam-session-detail').then((m) => m.ExamSessionDetail),
    ...staff({ permissions: ExamSessionAccess.detail }),
  },
  {
    path: 'ref-tests',
    loadComponent: () => import('./ref-tests/list/list-ref-tests').then((m) => m.ListRefTests),
    ...staff({ permissions: [Permissions.RefTests.ViewList] }),
  },
  {
    path: 'ref-tests/create',
    loadComponent: () =>
      import('./ref-tests/create/create-ref-tests').then((m) => m.CreateRefTests),
    ...staff({ permissions: [Permissions.RefTests.Create], feature: 'CreateStandalone' }),
  },
  {
    path: 'ref-tests/:id',
    loadComponent: () => import('./ref-tests/detail/ref-test-detail').then((m) => m.RefTestDetail),
    ...staff({ permissions: [Permissions.RefTests.ViewDetail] }),
    // Angular reuses the parent when switching between details and questions.
    runGuardsAndResolvers: 'always',
    children: [
      {
        path: '',
        redirectTo: 'details',
        pathMatch: 'full',
      },
      {
        path: 'details',
        loadComponent: () =>
          import('./ref-tests/detail/components/ref-test-detail-tab/ref-test-detail-tab').then(
            (m) => m.RefTestDetailTab,
          ),
      },
      {
        path: 'questions',
        loadComponent: () =>
          import('./ref-tests/detail/components/ref-test-questions-tab/ref-test-questions-tab').then(
            (m) => m.RefTestQuestionsTab,
          ),
        ...staff({
          permissions: [Permissions.RefTests.ViewDetailQuestions],
          feature: 'StaffQuestionReview',
        }, { child: true }),
      },
    ],
  },
  {
    path: 'participant-groups',
    loadComponent: () =>
      import('./participant-groups/participant-group-library').then((m) => m.ParticipantGroupLibrary),
    ...staff({
      permissions: [Permissions.ParticipantGroups.View, Permissions.ParticipantGroups.Edit],
      feature: 'ManageParticipantGroups',
    }),
  },
  {
    path: 'audit-logs',
    loadComponent: () => import('./audit-logs/list-audit-logs').then((m) => m.ListAuditLogs),
    ...staff({ permissions: [Permissions.AuditLogs.View], feature: 'AuditBrowser' }),
  },
  {
    path: 'settings',
    loadComponent: () => import('./settings/settings').then((m) => m.Settings),
    ...staff({ permissions: [Permissions.Settings.View] }),
  },
  {
    path: 'mailbox-review',
    loadComponent: () => import('./mailbox-review/mailbox-review').then((m) => m.MailboxReview),
    ...staff({ permissions: [Permissions.Privacy.ReviewMailbox] }),
  },
  {
    path: 'ref-test',
    pathMatch: 'full',
    canActivate: [refTestInvitationFragmentGuard],
    loadComponent: () =>
      import('./ref-test/welcome/ref-test-welcome').then((m) => m.RefTestWelcome),
  },
  {
    path: 'ref-test/welcome',
    pathMatch: 'full',
    canActivate: [refTestSessionGuard],
    loadComponent: () =>
      import('./ref-test/welcome/ref-test-welcome').then((m) => m.RefTestWelcome),
  },
  {
    path: 'ref-test/take',
    pathMatch: 'full',
    canActivate: [refTestTakeGuard],
    loadComponent: () => import('./ref-test/take/take-ref-test').then((m) => m.TakeRefTest),
    canDeactivate: [refTestGuard],
  },
  {
    path: '**',
    redirectTo: '',
  },
];
