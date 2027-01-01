import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import {
  ActivatedRouteSnapshot, CanActivateFn, convertToParamMap, provideRouter, Route, Routes,
  RouterStateSnapshot, UrlTree,
} from '@angular/router';
import { firstValueFrom, Observable } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { routes } from '../app.routes';
import { Permissions } from '../auth/models/permissions';
import { FeatureAction, featureActions, FeatureCapabilities } from './feature-capabilities';

type RoutePolicy = { guards: number } & ({ action: FeatureAction } | { reason: string });
type ActionPolicy = { actions?: readonly FeatureAction[]; reason?: string };

// Keep redirects and essential participants in the same inventory as optional staff entry points.
const paths: Record<string, RoutePolicy> = {
  '/': { guards: 0, reason: 'Public landing page and staff recovery' },
  '/privacy': { guards: 0, reason: 'Privacy notice' },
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

  it('executes each optional route guard against the corresponding capability', async () => {
    const has = vi.fn(() => false);
    const refresh = vi.fn().mockResolvedValue(undefined);
    TestBed.configureTestingModule({
      providers: [provideRouter([]), { provide: FeatureCapabilities, useValue: { status: signal('ready'), has, refresh } }],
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
