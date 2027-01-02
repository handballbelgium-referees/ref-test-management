import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import {
  ActivatedRouteSnapshot, CanActivateFn, convertToParamMap, provideRouter, Route, Routes,
  RouterStateSnapshot, UrlTree,
} from '@angular/router';
import { DocumentNode, getOperationAST, Kind, parse, visit } from 'graphql';
import { firstValueFrom, Observable, of } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import * as generated from '../../../graphql/generated';
import { routes } from '../app.routes';
import { authGuard } from '../auth/guards/auth-guard';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { operationAudience, publicOperations, staffOperations } from '../auth/services/staff-transport';
import { FeatureAction, featureActions, FeatureCapabilities } from './feature-capabilities';

type RoutePolicy = { guards: number } & ({ action: FeatureAction } | { reason: string });
type ActionPolicy = { actions?: readonly FeatureAction[]; reason?: string };

// Keep redirects and essential participants in the same inventory as optional staff entry points.
const paths: Record<string, RoutePolicy> = {
  '/': { guards: 0, reason: 'Public landing page and staff recovery' },
  '/privacy': { guards: 0, reason: 'Current and archived notices remain available without staff capabilities' },
  '/privacy/export-request': { guards: 0, reason: 'Start a personal data request' },
  '/privacy/export-confirmation': { guards: 1, reason: 'Verify a personal data request' },
  '/privacy/withdrawal-request': { guards: 0, reason: 'Request consent withdrawal' },
  '/privacy/withdrawal-confirmation': { guards: 1, reason: 'Verify consent withdrawal' },
  '/cookies': { guards: 0, reason: 'Cookie notice' },
  '/ref-test': { guards: 1, reason: 'Exchange the participant invitation' },
  '/ref-test/welcome': { guards: 1, reason: 'Admit or resume an exam' },
  '/ref-test/take': { guards: 1, reason: 'Allow the participant to complete the exam' },
  '/ref-tests': { guards: 2, reason: 'Support existing attempts' },
  '/ref-tests/create': { guards: 3, action: 'CreateStandalone' },
  '/ref-tests/:id': { guards: 2, reason: 'Authorized support for an existing attempt' },
  '/ref-tests/:id/': { guards: 0, reason: 'Route to the protected details view' },
  '/ref-tests/:id/details': { guards: 0, reason: 'Details and corrections inherit staff authorization' },
  '/ref-tests/:id/questions': { guards: 2, action: 'StaffQuestionReview' },
  '/exam-sessions': { guards: 3, reason: 'Find existing sittings' },
  '/exam-sessions/create': { guards: 6, action: 'CreateSessions' },
  '/exam-sessions/:id': { guards: 3, reason: 'Support existing entries, retries and publication' },
  '/participant-groups': { guards: 4, action: 'ManageParticipantGroups' },
  '/audit-logs': { guards: 3, action: 'AuditBrowser' },
  '/settings': { guards: 2, reason: 'Authorized operators must be able to restore a disabled capability' },
  '/mailbox-review': { guards: 2, reason: 'Mandatory privacy review remains available during a settings outage' },
  '/**': { guards: 0, reason: 'Unknown routes return home' },
};

const ref = Permissions.RefTests;
const actions: Record<string, ActionPolicy> = {
  [Permissions.Superadmin]: { reason: 'Grant expansion still requires feature checks' },
  [ref.All]: { reason: 'Wildcard for RefTest grants only' },
  [ref.Create]: { actions: [
    'CreateStandalone', 'CreateBatch', 'SubmitForApproval', 'PasteParticipants', 'CustomWindows',
    'ChooseQuestions', 'IndividualDraw', 'NewAutoInvitations', 'NewAutoResults', 'ImportParticipantGroups',
  ] },
  [ref.ConfigureScoring]: { actions: ['CustomScoring'] },
  [ref.ConfigurePublication]: { actions: ['CustomPublication'] },
  [ref.PublishResults]: { reason: 'Existing manual releases remain available' },
  [ref.CreateExamSession]: { actions: ['CreateSessions', 'ImportParticipantGroups'] },
  [ref.AddExamSessionEntries]: { actions: ['AddSessionEntries', 'PasteParticipants', 'SubmitForApproval'] },
  [ref.RetryExamSessionEntries]: { reason: 'Recovery of an already committed enrollment' },
  [ref.RescheduleExamSession]: { actions: ['MoveSessionWindow', 'ChangeNotifications', 'NewAutoInvitations'] },
  [ref.Reschedule]: { actions: ['MoveAttemptWindow', 'ChangeNotifications', 'NewAutoInvitations'] },
  [ref.Delete]: { actions: ['DeleteTests', 'BulkActions'] },
  [ref.UpdateDetails]: { reason: 'Basic corrections remain available', actions: ['RequestInvitations', 'DispatchInvitations'] },
  [ref.UpdateConfiguration]: { actions: ['ChangeConfiguration', 'ChooseQuestions', 'RedrawQuestions'] },
  [ref.UpdateNotifications]: { reason: 'Opt-out remains available', actions: [
    'ChangeNotifications', 'NewAutoInvitations', 'NewAutoResults',
  ] },
  [ref.ExtendTime]: { actions: ['GrantExtraTime'] },
  [ref.RegenerateToken]: { actions: ['RotateLink', 'RequestInvitations', 'DispatchInvitations'] },
  [ref.Reset]: { actions: ['SoftReset', 'HardReset', 'RotateLink', 'RequestInvitations', 'DispatchInvitations', 'BulkActions'] },
  [ref.Revive]: { actions: ['Revive', 'DispatchInvitations', 'BulkActions'] },
  [ref.Approve]: { reason: 'A single approval or rejection is essential', actions: ['BulkActions'] },
  [ref.SendInvitations]: { actions: ['RequestInvitations', 'DispatchInvitations', 'BulkActions'] },
  [ref.SendResults]: { actions: ['RequestResults', 'DispatchResults', 'BulkActions'] },
  [ref.SendReport]: { actions: ['RequestReports'] },
  [ref.ViewList]: { reason: 'Existing attempts and statuses remain visible', actions: ['ColumnPreferences', 'StaffLiveUpdates'] },
  [ref.ViewExamSessions]: { reason: 'Existing session directory' },
  [ref.ViewExamSession]: { reason: 'Existing roster and totals', actions: ['StaffLiveUpdates'] },
  [ref.ViewDetail]: { reason: 'Authorized totals and corrections remain visible', actions: ['StaffLiveUpdates'] },
  [ref.ViewDetailQuestions]: { actions: ['StaffQuestionReview'] },
  [ref.ViewTitles]: { actions: ['SuggestTitles'] },
  [Permissions.Questions.All]: { reason: 'Wildcard for question grants only' },
  [Permissions.Questions.Search]: { actions: ['SearchQuestions'] },
  [Permissions.Questions.View]: { actions: ['LookupQuestions', 'PasteQuestions'] },
  [Permissions.AuditLogs.All]: { reason: 'Wildcard for audit grants only' },
  [Permissions.AuditLogs.View]: { actions: ['AuditBrowser'] },
  [Permissions.Settings.All]: { reason: 'Wildcard for operator grants only' },
  [Permissions.Settings.View]: { reason: 'Authorized operator visibility' },
  [Permissions.Settings.Edit]: { reason: 'Recovery from disabled options' },
  [Permissions.Privacy.ReviewMailbox]: { reason: 'Only explicitly designated staff may review a mailbox' },
  [Permissions.Templates.All]: { reason: 'Wildcard for the template library only' },
  [Permissions.Templates.View]: { actions: ['Templates'] },
  [Permissions.Templates.Edit]: { actions: ['Templates'] },
  [Permissions.ParticipantGroups.All]: { reason: 'Wildcard for participant group grants only' },
  [Permissions.ParticipantGroups.View]: { actions: ['ManageParticipantGroups', 'ImportParticipantGroups'] },
  [Permissions.ParticipantGroups.Edit]: { actions: ['ManageParticipantGroups'] },
};

function routeEntries(tree: Routes, parent = ''): [string, Route][] {
  return tree.flatMap((route): [string, Route][] => {
    if (route.path === undefined || route.loadChildren) throw new Error('Unclassified route group');
    const path = parent + '/' + route.path;
    return [[path, route], ...routeEntries(route.children ?? [], path)];
  });
}

function exactKeys(discovered: string[], declared: string[]) {
  if (new Set(discovered).size !== discovered.length ||
    discovered.some(key => !declared.includes(key)) || declared.some(key => !discovered.includes(key))) {
    throw new Error('Unclassified or obsolete entry');
  }
}

// Inspect the parsed definitions, including case and operation kind. The generated
// export name can differ from the actual operation sent to the server.
const documents = Object.entries(generated)
  .filter(([name]) => name.endsWith('Document'))
  .map(([, value]) => value as DocumentNode);

function verifyOperations(input: readonly DocumentNode[]) {
  const discovered = input.map(document => {
    const operation = getOperationAST(document);
    if (!operation?.name) throw new Error('Expected one named operation per document');
    const name = operation.name.value;
    const audience = operationAudience(name, operation.operation);
    if (!audience) throw new Error('Unclassified operation ' + name);
    return [audience, operation.operation, name].join(' ');
  });
  const declared = Object.entries({ public: publicOperations, staff: staffOperations })
    .flatMap(([audience, groups]) => Object.entries(groups)
      .flatMap(([kind, names]) => names.map(name => [audience, kind, name].join(' '))));
  if (declared.length !== discovered.length) throw new Error('Duplicate or missing operation');
  exactKeys(discovered, declared);
}

function verify(tree: Routes, features: readonly string[], policies: Record<string, ActionPolicy>) {
  const entries = routeEntries(tree);
  exactKeys(entries.map(([name]) => name), Object.keys(paths));
  for (const [name, route] of entries) {
    const policy = paths[name];
    if ((route.canActivate?.length ?? 0) !== policy.guards ||
      ('action' in policy ? !features.includes(policy.action) : !policy.reason.trim())) {
      throw new Error('Invalid route policy for ' + name);
    }
  }
  const grants = Object.values(Permissions).flatMap(group => typeof group === 'string' ? [group] : Object.values(group));
  exactKeys(grants, Object.keys(policies));
  for (const [grant, policy] of Object.entries(policies)) {
    if (!policy.actions?.length && !policy.reason?.trim()) throw new Error('Missing reason for ' + grant);
  }
  exactKeys([...features], [...new Set(Object.values(policies).flatMap(policy => policy.actions ?? []))]);
}

describe('Staff feature coverage', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('classifies every route, permission and allowlisted action in both directions', () => {
    verify(routes, featureActions, actions);
  });

  it('uses the same requirements for activation and mounted staff routes only', () => {
    const required: Record<string, readonly string[]> = {
      '/ref-tests': [ref.ViewList],
      '/ref-tests/create': [ref.Create],
      '/ref-tests/:id': [ref.ViewDetail],
      '/ref-tests/:id/questions': [ref.ViewDetailQuestions],
      '/exam-sessions': ExamSessionAccess.directory,
      '/exam-sessions/create': ExamSessionAccess.create,
      '/exam-sessions/:id': ExamSessionAccess.detail,
      '/participant-groups': [Permissions.ParticipantGroups.View, Permissions.ParticipantGroups.Edit],
      '/audit-logs': [Permissions.AuditLogs.View],
      '/settings': [Permissions.Settings.View],
      '/mailbox-review': [Permissions.Privacy.ReviewMailbox],
    };
    for (const [path, route] of routeEntries(routes)) {
      const policy = paths[path];
      const access = route.data?.['staffAccess'];
      if (required[path]) {
        expect(access?.permissions, path).toEqual(required[path]);
        expect(access?.feature, path).toBe('action' in policy ? policy.action : undefined);
        // Questions reuse the parent. Every entry and child navigation must
        // cross the sign-in check before a permission or feature decision.
        if (path !== '/ref-tests/:id/questions') expect(route.canActivate?.[0], path).toBe(authGuard);
        if (path === '/ref-tests/:id') expect(route.runGuardsAndResolvers).toBe('always');
      } else {
        expect(access, path).toBeUndefined();
        expect(route.canActivate ?? [], path).not.toContain(authGuard);
      }
      if (path === '/exam-sessions/create') expect(route.data?.['examSession']).toBe(true);
    }
  });

  it('classifies each generated operation exactly once and keeps only public flows unbound', () => {
    expect(documents).toHaveLength(77);
    expect(staffOperations['mutation']).toHaveLength(36);
    verifyOperations(documents);
    exactKeys(Object.values(publicOperations).flat(), [
      'GetEnabledLanguages', 'GetIdentityProvider', 'GetScoreConfiguration', 'getResultsEmailDelayMinutes',
      'GetPrivacyNotice', 'GetRefTestByToken', 'CreateRefTestSession', 'AcceptPrivacyNotice', 'StartRefTest',
      'SaveRefTestProgress', 'CompleteRefTest', 'WithdrawConsent', 'RequestPersonalDataExport',
      'ConfirmPersonalDataExport', 'RequestPrivacyWithdrawal', 'ConfirmPrivacyWithdrawal',
      'RefTestTimeExtended', 'RefTestSessionLock',
    ]);
  });

  it('confines the offer revision and confirmation receipt to the intended public operations', () => {
    const offers: string[] = [];
    const receipts: string[] = [];
    for (const document of documents) {
      const operation = getOperationAST(document)!;
      const name = operation.name!.value;
      visit(operation, {
        Field(field) {
          if (field.name.value === 'noticeReceiptId') receipts.push(name);
          if (field.name.value !== 'noticeOfferRevision') return;
          offers.push(name);
          const include = field.directives?.find(d => d.name.value === 'include');
          expect(include?.arguments?.find(a => a.name.value === 'if')?.value).toMatchObject({
            kind: Kind.VARIABLE, name: { value: 'includeNotice' },
          });
          const optIn = operation.variableDefinitions?.find(v => v.variable.name.value === 'includeNotice');
          expect(optIn?.defaultValue).toMatchObject({ kind: Kind.BOOLEAN, value: false });
        },
      });
    }
    expect(offers).toEqual(['GetRefTestByToken']);
    expect(receipts).toEqual(['AcceptPrivacyNotice']);
    for (const name of ['GetPrivacyNotice', 'GetRefTestByToken'])
      expect(operationAudience(name, 'query')).toBe('public');
    for (const name of ['AcceptPrivacyNotice', 'CreateRefTestSession', 'StartRefTest'])
      expect(operationAudience(name, 'mutation')).toBe('public');
  });

  it('rejects unknown, mis-cased or misclassified operations', () => {
    expect(() => verifyOperations([...documents, parse('mutation FutureAction { __typename }')]))
      .toThrow('Unclassified operation');
    expect(operationAudience('sendReport', 'mutation')).toBe('staff');
    expect(operationAudience('SendReport', 'mutation')).toBeUndefined();
    expect(operationAudience('sendReport', 'query')).toBeUndefined();
    expect(operationAudience('GetPrivacyNotice', 'mutation')).toBeUndefined();
  });

  it('executes each optional route guard against the corresponding capability', async () => {
    const has = vi.fn(() => false);
    const refresh = vi.fn().mockResolvedValue(undefined);
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: Auth, useValue: { authenticationState$: of({ status: 'authenticated' }) } },
        { provide: FeatureCapabilities, useValue: { status: signal('ready'), has, refresh } },
      ],
    });
    for (const [name, route] of routeEntries(routes)) {
      const policy = paths[name];
      if (!('action' in policy)) continue;
      const guard = route.canActivate!.at(-1) as CanActivateFn;
      const snapshot = { parent: { paramMap: convertToParamMap({ id: 'attempt' }) } } as ActivatedRouteSnapshot;
      const result = TestBed.runInInjectionContext(() =>
        firstValueFrom(guard(snapshot, {} as RouterStateSnapshot) as Observable<boolean | UrlTree>));
      await vi.waitFor(() => expect(refresh).toHaveBeenCalledOnce());
      TestBed.tick();
      expect(await result).toBeInstanceOf(UrlTree);
      expect(has).toHaveBeenCalledExactlyOnceWith(policy.action);
      refresh.mockClear();
      has.mockClear();
    }
  });

  it('rejects future routes, missing guards, orphan actions and undocumented exceptions', () => {
    expect(() => verify([...routes, { path: 'download' }], featureActions, actions)).toThrow('Unclassified');
    expect(() => verify(routes.map(route => route.path === 'audit-logs' ? { ...route, canActivate: [] } : route),
      featureActions, actions)).toThrow('Invalid route policy');
    expect(() => verify(routes, [...featureActions, 'FutureFeature'], actions)).toThrow('Unclassified');
    expect(() => verify(routes, featureActions.filter(key => key !== 'PasteQuestions'), actions)).toThrow('Unclassified');
    expect(() => verify(routes, featureActions, { ...actions, [ref.PublishResults]: {} })).toThrow('Missing reason');
  });
});
