import { TestBed } from '@angular/core/testing';
import { NEVER } from 'rxjs';
import { PendingDetailEdits } from './pending-detail-edits';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { afterEach, expect, it } from 'vitest';
import type { GetRefTestByIdQuery, UpdateRefTestNotificationSettingsInput } from '../../../../../graphql/generated';
import { completeParticipant } from '../../services/ref-test-cache-updater';
import { detailState, questionFailure, RefTestDetailData } from './ref-test-detail-data';

const empty = { refreshing: false, retry: false };
const record = { __typename: 'RefTest', id: 'one' } as Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;
const ready = { ...empty, record };

it('only retains an existing record inside the same refreshing watch', () => {
  expect(detailState(empty, { loading: true }).record).toBeUndefined();
  expect(detailState(ready, { loading: true })).toEqual({ ...ready, refreshing: true });
  const changed = { ...record, isAnonymized: true };
  expect(detailState(ready, { loading: false, data: { refTest: changed } }).record).toBe(changed);
});

it.each([0, 408, 429, 503])('offers retry for a temporary failure %i', status => {
  const failed = detailState(ready, { loading: false, error: { status } });
  expect(failed).toEqual({ ...ready, retry: true });
  expect(detailState(failed, { loading: false, data: { refTest: record } })).toEqual(ready);
});

it.each([401, 403, 404, undefined])('retires the record on a terminal or unknown error %s', status => {
  expect(detailState(ready, { loading: false, error: { status } })).toEqual(empty);
});

it('retains the last good record without enabling save after an incomplete read or transport interruption', () => {
  for (const result of [{ incomplete: true }, { error: new TypeError() }]) {
    expect(detailState(ready, { loading: false, ...result })).toEqual({ ...ready, retry: true });
  }
});

it('recovers only isolated question service errors, independently of message text', () => {
  const path = ['refTest', 'questions'];
  const legacy = { message: 'Unavailable', path };
  const classified = { message: 'Temporary', path, extensions: { code: 'QUESTIONS_UNAVAILABLE' } };
  const denied = { ...legacy, extensions: { code: 'FORBIDDEN' } };
  const wrap = (errors: (typeof legacy)[]) => new CombinedGraphQLErrors({ errors });
  expect(questionFailure(wrap([classified]))).toBe('temporary');
  expect(questionFailure(wrap([legacy]))).toBe('verify');
  expect(questionFailure(wrap([classified, denied]))).toBeUndefined();
  expect(questionFailure(wrap([{ ...classified, path: ['refTest'] }]))).toBeUndefined();
});

it('requires an explicit, current participant snapshot without requiring optional fields', () => {
  const active = { ...record, editRevision: '1', status: 'PENDING' as const, firstName: 'Test',
    lastName: 'User', name: 'Test User', email: 'test@example.invalid', invitationSent: false,
    isAnonymized: false, rejectionReason: null };
  expect(completeParticipant(active, 'one')).toBe(true);
  expect(completeParticipant({ ...active, status: 'UNKNOWN' } as unknown as typeof record, 'one')).toBe(false);
  expect(completeParticipant(active, 'two')).toBe(false);
  for (const key of ['editRevision', 'status', 'firstName', 'lastName', 'name', 'email', 'invitationSent', 'isAnonymized']) {
    for (const value of [undefined, null]) {
      expect(completeParticipant({ ...active, [key]: value }, 'one')).toBe(false);
    }
  }
  expect(completeParticipant({ ...active, isAnonymized: true }, 'one')).toBe(false);
});
afterEach(() => TestBed.resetTestingModule());

function notificationDispatch() {
  const edits = TestBed.inject(PendingDetailEdits);
  const sent: unknown[] = [];
  const current = {
    id: 'one', editRevision: '1', status: 'PENDING', invitationSent: false, resultsSent: false,
    sendInvitationsAutomatically: false, sendResultsAutomatically: false,
  };
  const state = { allowed: true, ready: true };
  const service = {
    refTestId: () => 'one', refTestData: () => current, eligibility: () => current,
    editorReady: () => state.ready && !edits.current('one'), editing: () => true,
    _permissions: { hasPermission: () => state.allowed },
    edits,
    _updateRefTestNotificationSettingsGQL: {
      mutate: ({ variables }: { variables: unknown }) => {
        sent.push(JSON.parse(JSON.stringify(variables)));
        return NEVER;
      },
    },
  } as unknown as RefTestDetailData;
  const save = (changes: Partial<UpdateRefTestNotificationSettingsInput>) =>
    RefTestDetailData.prototype.updateRefTestNotificationSettings.call(service,
      { id: 'one', expectedRevision: '1', ...changes });
  return { current, save, sent, edits, state };
}

it.each([true, false])('T87 filters mixed inputs before dispatch, invitation sent = %s', sentInvitation => {
  const { current, save, sent } = notificationDispatch();
  const invitations = 'sendInvitationsAutomatically';
  const results = 'sendResultsAutomatically';
  current.status = sentInvitation ? 'IN_PROGRESS' : 'PENDING';
  current.invitationSent = sentInvitation;
  current.resultsSent = !sentInvitation;
  const input = sentInvitation ? { [invitations]: true, [results]: true } : { [results]: true, [invitations]: true };
  save(input);
  save(input);
  expect(sent).toEqual([{ input: { id: 'one', expectedRevision: '1', [sentInvitation ? results : invitations]: true } }]);
});

it('T87 ignores empty, unchanged, null and restricted inputs without claiming and preserves false', () => {
  const { current, save, sent, edits } = notificationDispatch();
  current.invitationSent = current.sendResultsAutomatically = true;
  save({});
  save({ sendResultsAutomatically: null });
  save({ sendResultsAutomatically: true });
  save({ sendInvitationsAutomatically: true });
  expect(edits.current('one')).toBeUndefined();
  expect(sent).toEqual([]);
  save({ sendResultsAutomatically: false });
  expect(sent).toEqual([{ input: { id: 'one', expectedRevision: '1', sendResultsAutomatically: false } }]);
});

it('T87 checks access, readiness, identity, terminal status and revision at dispatch', () => {
  const { current, state, save, sent, edits } = notificationDispatch();
  const input = { sendResultsAutomatically: true };
  save({ ...input, id: 'two' });
  save({ ...input, expectedRevision: '0' });
  current.status = 'EXPIRED';
  save(input);
  current.status = 'PENDING';
  state.ready = false;
  save(input);
  state.ready = true;
  state.allowed = false;
  save(input);
  expect(edits.current('one')).toBeUndefined();
  expect(sent).toEqual([]);
  state.allowed = true;
  save(input);
  expect(sent).toHaveLength(1);
});
