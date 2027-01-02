import { DestroyRef, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { visit } from 'graphql';
import { BehaviorSubject, defer, Subject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  ExtendRefTestTimeGQL, GetRefTestByIdGQL, RecipientCorrectionOutcome, RefTestUpdatedGQL,
  RegenerateRefTestTokenGQL, ResetRefTestsGQL, ReviveRefTestsGQL, SendRefTestInvitationsGQL,
  SendRefTestResultsGQL, UpdateRefTestConfigurationGQL, UpdateRefTestDetailsDocument,
  UpdateRefTestDetailsGQL, UpdateRefTestDetailsInput, UpdateRefTestNotificationSettingsGQL,
} from '../../../../../graphql/generated';
import { Permissions } from '../../../auth/models/permissions';
import { Auth } from '../../../auth/services/auth';
import { PermissionsService } from '../../../auth/services/permissions';
import { ErrorReporter } from '../../../services/error-reporter';
import { FeatureCapabilities } from '../../../services/feature-capabilities';
import { RefTestCacheUpdater } from '../../services/ref-test-cache-updater';
import { RefTestDetailData } from './ref-test-detail-data';

describe('RefTest detail transport', () => {
  const { ViewDetail, UpdateDetails, SendInvitations } = Permissions.RefTests;
  const snapshot = { __typename: 'RefTest', id: 'target', version: 7, invitationSent: true };
  const input: UpdateRefTestDetailsInput = {
    id: 'target', expectedVersion: 7, firstName: 'Test', lastName: 'Fixture',
    email: 'corrected@example.invalid', confirmSameParticipant: true, resendInvitation: false,
  };
  const user = signal({ sub: 'staff' });
  const authenticationState = signal({ status: 'authenticated' });
  const permissions = signal<string[]>([]);
  const features = signal<string[]>([]);
  const revision = signal(1);
  const report = vi.fn();
  const subscribe = vi.fn(() => updates.asObservable());
  const updateCacheFromSubscription = vi.fn(() => false);
  const invalidateSchedules = vi.fn();
  const refreshActiveDetail = vi.fn();
  const onSuccess = vi.fn();
  const onError = vi.fn();
  const refresh = vi.fn();
  const subscribed = vi.fn();
  const mutate = vi.fn(() => defer(() => {
    subscribed();
    return response;
  }));
  let response: Subject<unknown>;
  let reads: BehaviorSubject<unknown>;
  let updates: Subject<unknown>;
  let suspend: () => void;
  let resume: () => void;
  let retire: () => void;
  let detail: RefTestDetailData;
  let destroy: DestroyRef;

  beforeEach(() => {
    vi.clearAllMocks();
    user.set({ sub: 'staff' });
    authenticationState.set({ status: 'authenticated' });
    permissions.set([ViewDetail, UpdateDetails, SendInvitations]);
    revision.set(1);
    // StaffLiveUpdates and discretionary RotateLink are intentionally off.
    features.set(['RequestInvitations', 'DispatchInvitations']);
    response = new Subject();
    updates = new Subject();
    reads = new BehaviorSubject<unknown>({ data: { refTest: snapshot }, loading: false });
    const session = {
      locked: () => false,
      onSuspend: (callback: () => void) => { suspend = callback; return vi.fn(); },
      onReady: (callback: () => void) => { resume = callback; return vi.fn(); },
      onRetire: (callback: () => void) => { retire = callback; return vi.fn(); },
    };
    TestBed.configureTestingModule({
      providers: [
        RefTestDetailData,
        { provide: Auth, useValue: { user, authenticationState, session } },
        { provide: PermissionsService, useValue: { permissions, refresh, hasPermission: (key: string) => permissions().includes(key) } },
        { provide: FeatureCapabilities, useValue: { has: (key: string) => features().includes(key) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ErrorReporter, useValue: { report } },
        { provide: RefTestCacheUpdater, useValue: {
          revision, readRevision: () => revision(), setDetailQueryLoading: vi.fn(), replayPendingEvents: vi.fn(),
          clearSchedules: vi.fn(), invalidateSchedules, refreshActiveDetail, updateCacheFromSubscription,
        } },
        { provide: GetRefTestByIdGQL, useValue: { watch: () => ({
          valueChanges: reads.asObservable(), getCurrentResult: () => reads.value,
        }) } },
        { provide: UpdateRefTestDetailsGQL, useValue: { mutate } },
        { provide: RefTestUpdatedGQL, useValue: { subscribe } },
        ...[ExtendRefTestTimeGQL, RegenerateRefTestTokenGQL, ResetRefTestsGQL, ReviveRefTestsGQL,
          SendRefTestInvitationsGQL, SendRefTestResultsGQL, UpdateRefTestConfigurationGQL, UpdateRefTestNotificationSettingsGQL]
          .map(provide => ({ provide, useValue: {} })),
      ],
    });
    detail = TestBed.inject(RefTestDetailData);
    destroy = TestBed.inject(DestroyRef);
    detail.setRefTestId('target');
    TestBed.tick();
  });

  afterEach(() => { TestBed.resetTestingModule(); });

  function watchUpdates() {
    features.update(actions => [...actions, 'StaffLiveUpdates']);
    TestBed.runInInjectionContext(() => detail.subscribeToRefTestUpdates(destroy).subscribe());
    TestBed.tick();
    expect(subscribe).toHaveBeenCalledExactlyOnceWith({ variables: { id: 'target' }, fetchPolicy: 'no-cache' });
  }

  it('only signals an unknown detail event and keeps receiving updates if reporting fails', () => {
    watchUpdates();
    const readPayload = vi.fn(() => { throw new Error('Unexpected access'); });
    const event = { id: 'target', __typename: 'UnknownDetailEvent', get payload() { return readPayload(); } };
    report.mockImplementationOnce(() => { throw new Error('Unavailable'); });
    updates.next({ data: { refTestUpdated: event } });
    updates.next({ data: { refTestUpdated: { id: 'target', __typename: 'RefTestRescheduled' } } });

    expect(report.mock.calls).toEqual([['CLIENT_STREAM']]);
    expect(readPayload).not.toHaveBeenCalled();
    expect(invalidateSchedules).toHaveBeenCalledOnce();
    expect(detail.manualUpdates()).toBe(false);
  });

  it('silently falls back after a private stream failure and reconnects only for a valid session', () => {
    watchUpdates();
    updates.error(new Error('Disconnected'));
    TestBed.tick();
    expect(detail.manualUpdates()).toBe(true);
    expect(subscribe).toHaveBeenCalledOnce();
    suspend();
    updates = new Subject();
    resume();
    TestBed.tick();
    expect(subscribe).toHaveBeenCalledTimes(2);
    expect(updates.observed).toBe(true);
    expect(detail.manualUpdates()).toBe(false);

    retire();
    updates.next({ data: { refTestUpdated: { id: 'target', __typename: 'UnknownDetailEvent' } } });
    TestBed.tick();
    resume();
    TestBed.tick();
    expect(updates.observed).toBe(false);
    expect(subscribe).toHaveBeenCalledTimes(2);
    expect(updateCacheFromSubscription).not.toHaveBeenCalled();
    expect(report).not.toHaveBeenCalled();
  });

  const submit = (changes: Partial<UpdateRefTestDetailsInput> = {}) =>
    detail.editParticipantDetails({ ...input, ...changes }, destroy, { onSuccess, onError });

  function finish(recipientCorrectionOutcome: RecipientCorrectionOutcome | null, id = 'target') {
    response.next({ data: { updateRefTestDetails: { refTest: { id, recipientCorrectionOutcome }, errors: null } } });
    response.complete();
  }

  it('only selects the target, outcome and typed error discriminator', () => {
    const fields: string[] = [];
    visit(UpdateRefTestDetailsDocument, { Field(node) { fields.push(node.name.value); } });
    expect(fields).toEqual(['updateRefTestDetails', 'refTest', 'id', 'recipientCorrectionOutcome', 'errors', '__typename']);
  });

  it('drops the accepted answer projection when only the question grant is revoked', () => {
    const row = { ...snapshot, questions: [{ number: '1' }], selectedAnswerIds: ['selection'] };
    features.update(actions => [...actions, 'StaffQuestionReview']);
    permissions.update(grants => [...grants, Permissions.RefTests.ViewDetailQuestions]);
    reads.next({ data: { refTest: row }, loading: false });
    TestBed.tick();
    expect(detail.refTestData().selectedAnswerIds).toEqual(['selection']);
    const old = reads;
    reads = new BehaviorSubject<unknown>({ data: { refTest: row }, loading: false });
    permissions.set([ViewDetail, UpdateDetails, SendInvitations]);
    expect(detail.loading()).toBe(false);
    expect(detail.refTestData().questions).toBeUndefined();
    expect(detail.refTestData().selectedAnswerIds).toBeUndefined();
    TestBed.tick();
    expect(old.observed).toBe(false);
    expect(detail.refTestData().id).toBe('target');
    expect(detail.refTestData().questions).toBeUndefined();
    expect(detail.refTestData().selectedAnswerIds).toBeUndefined();
    expect(TestBed.inject(Router).navigate).not.toHaveBeenCalled();
  });

  it('submits the reviewed version once without caching and reports the committed outcome', () => {
    const state = submit({ resendInvitation: true });
    expect(state.loading()).toBe(true);
    expect(mutate).toHaveBeenCalledExactlyOnceWith({
      variables: { input: { ...input, resendInvitation: true } }, fetchPolicy: 'no-cache',
    });
    expect(onSuccess).not.toHaveBeenCalled();
    finish('REQUESTED');
    expect(state.loading()).toBe(false);
    expect(state.success()).toBe(true);
    expect(onSuccess).toHaveBeenCalledExactlyOnceWith('REQUESTED');
    expect(onError).not.toHaveBeenCalled();
    expect(invalidateSchedules).toHaveBeenCalledOnce();
    expect(refreshActiveDetail).not.toHaveBeenCalled();
  });

  it('reports a carried promise without asking for a new send or requiring mail grants', () => {
    permissions.set([ViewDetail, UpdateDetails]);
    features.set([]);
    reads.next({ data: { refTest: { ...snapshot, invitationSent: false } }, loading: false });
    submit();
    finish('CARRIED');
    expect(onSuccess).toHaveBeenCalledExactlyOnceWith('CARRIED');
    expect(invalidateSchedules).toHaveBeenCalledOnce();
  });

  it('rejects stale targets, absent versions and a newly loaded version without replacing the input', () => {
    submit({ id: 'other' });
    submit({ expectedVersion: null });
    reads.next({ data: { refTest: { ...snapshot, version: 8 } }, loading: false });
    submit();
    expect(mutate).not.toHaveBeenCalled();
    expect(invalidateSchedules).toHaveBeenCalledTimes(3);
    expect(onError.mock.calls.map(([error]) => error.message)).toEqual(Array(3).fill('RECIPIENT_STALE'));
  });

  it('refuses an edit when the query is invalidated and no fresh row has loaded', () => {
    revision.set(2);
    submit();
    expect(mutate).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledExactlyOnceWith(new Error('RECIPIENT_STALE'));
  });

  it.each([ViewDetail, UpdateDetails])('checks %s again before writing', permission => {
    permissions.update(grants => grants.filter(grant => grant !== permission));
    submit();
    expect(mutate).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledExactlyOnceWith(new Error('REFTEST_FORBIDDEN'));
  });

  it.each(['RequestInvitations', 'DispatchInvitations', 'grant', 'undelivered'])(
    'does not silently drop a requested send when blocked by %s', blocker => {
      features.update(current => current.filter(key => key !== blocker));
      if (blocker === 'grant') permissions.set([ViewDetail, UpdateDetails]);
      if (blocker === 'undelivered') reads.next({ data: { refTest: { ...snapshot, invitationSent: false } }, loading: false });
      submit({ resendInvitation: true });
      expect(mutate).not.toHaveBeenCalled();
      expect(onError).toHaveBeenCalledExactlyOnceWith(new Error('RECIPIENT_INVITATION_UNAVAILABLE'));
    },
  );

  it('refreshes after a dropped response without retry, success or telemetry', () => {
    const state = submit({ resendInvitation: true });
    response.error(new TypeError('Connection lost after request'));
    expect(state.loading()).toBe(false);
    expect(state.success()).toBe(false);
    expect(mutate).toHaveBeenCalledOnce();
    expect(subscribed).toHaveBeenCalledOnce();
    expect(onSuccess).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledExactlyOnceWith(new Error('REFTEST_OUTCOME_UNKNOWN'));
    expect(invalidateSchedules).toHaveBeenCalledOnce();
    expect(report).not.toHaveBeenCalled();
  });

  it.each([
    ['RECIPIENT_REVIEW_REQUIRED', 'RECIPIENT_REVIEW_REQUIRED', 0],
    ['RECIPIENT_STALE', 'RECIPIENT_STALE', 1],
    ['AUTH_NOT_AUTHORIZED', 'REFTEST_FORBIDDEN', 0],
    ['UNRECOGNIZED', 'REFTEST_OUTCOME_UNKNOWN', 1],
  ] as const)('maps %s without forwarding the server message', (code, expected, refreshes) => {
    submit();
    response.error(new CombinedGraphQLErrors({ errors: [{ message: 'Untrusted message', extensions: { code } }] }));
    expect(onError).toHaveBeenCalledExactlyOnceWith(new Error(expected));
    expect(onSuccess).not.toHaveBeenCalled();
    expect(invalidateSchedules).toHaveBeenCalledTimes(refreshes);
    expect(report).not.toHaveBeenCalled();
  });

  it('treats a denied outcome field as uncertain even if the mutation returned an id', () => {
    submit();
    const data = { updateRefTestDetails: { refTest: { id: 'target', recipientCorrectionOutcome: null } } };
    response.next({ data, error: new CombinedGraphQLErrors({ data, errors: [{
      message: 'Denied', extensions: { code: 'AUTH_NOT_AUTHORIZED' },
      path: ['updateRefTestDetails', 'refTest', 'recipientCorrectionOutcome'],
    }] }) });
    response.complete();
    expect(onSuccess).not.toHaveBeenCalled();
    expect(onError.mock.calls[0][0].message).toBe('REFTEST_OUTCOME_UNKNOWN');
    expect(refresh).toHaveBeenCalledOnce();
    expect(invalidateSchedules).toHaveBeenCalledOnce();
  });

  it.each(['missing outcome', 'wrong id', 'typed error'])('does not confirm a payload with %s', reason => {
    submit();
    if (reason === 'typed error') {
      response.next({ data: { updateRefTestDetails: { refTest: null, errors: [{ __typename: 'RefTestNotFoundError' }] } } });
      response.complete();
    } else finish(reason === 'wrong id' ? 'REVOKED' : null, reason === 'wrong id' ? 'other' : 'target');
    expect(onSuccess).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledExactlyOnceWith(new Error(
      reason === 'typed error' ? 'RECIPIENT_STALE' : 'REFTEST_OUTCOME_UNKNOWN',
    ));
    expect(invalidateSchedules).toHaveBeenCalledOnce();
  });

  it.each(['identity', 'sign-out', 'grant', 'target', 'round trip'])('ignores late responses after a change of %s', change => {
    submit({ resendInvitation: true });
    if (change === 'identity') user.set({ sub: 'other-staff' });
    if (change === 'sign-out') authenticationState.set({ status: 'anonymous' });
    if (change === 'grant') permissions.set([ViewDetail, UpdateDetails]);
    if (change === 'target' || change === 'round trip') detail.setRefTestId('other');
    if (change === 'round trip') detail.setRefTestId('target');
    if (change === 'sign-out') response.error(new Error('Disconnected'));
    else finish('REQUESTED');
    expect(onSuccess).not.toHaveBeenCalled();
    expect(onError).not.toHaveBeenCalled();
    expect(invalidateSchedules).toHaveBeenCalledOnce();
  });
});
