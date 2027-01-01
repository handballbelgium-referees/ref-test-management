import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { print } from 'graphql';
import { NEVER, of, Subject, throwError } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  AddExamSessionEntriesGQL,
  CreateExamSessionGQL,
  ExamSessionsInvalidatedDocument,
  ExamSessionsInvalidatedGQL,
  GetExamSessionDocument,
  GetExamSessionGQL,
  GetExamSessionResultsGQL,
  GetExamSessionsGQL,
  RetryExamSessionEntriesGQL,
} from '../../../graphql/generated';
import { Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { reviewRoster, serverReview } from '../ref-tests/create/roster/roster-draft';
import { RefTestCacheUpdater } from '../ref-tests/services/ref-test-cache-updater';
import { FeatureCapabilities } from '../services/feature-capabilities';
import { ExamSessionData, rosterRefusal, RosterRefusal } from './exam-session-data';

const ref = Permissions.RefTests;
const id = '10000000-0000-0000-0000-000000000001';
const receipt = { sessionId: id, version: 1, accepted: 1, failed: 0, replayed: false, rows: [] };
const input = {
  requestId: crypto.randomUUID(), name: 'Spring', title: { name: 'Title' },
  numberOfQuestions: 20, maxTimeInMinutes: 45, rows: [], selection: 'SHARED_RANDOM' as const,
};

function setup(...extra: string[]) {
  const suspend = new Subject<void>();
  const ready = new Subject<void>();
  const retire = new Subject<void>();
  let requests = new AbortController();
  const listen = (source: Subject<void>) => (callback: () => void) => {
    const subscription = source.subscribe(callback);
    return () => subscription.unsubscribe();
  };
  const staff = {
    get lifetime() { return requests.signal; },
    locked: signal(false),
    onSuspend: listen(suspend),
    onReady: listen(ready),
    onRetire: listen(retire),
    pause: () => {
      staff.locked.set(true);
      suspend.next();
      requests.abort();
      requests = new AbortController();
    },
    resume: () => {
      staff.locked.set(false);
      ready.next();
    },
    retire: () => {
      staff.pause();
      retire.next();
    },
  };
  const permissions = signal([ref.ViewList, ref.ViewExamSession, ...extra]);
  const disabled = signal<string[]>([]);
  const isAuthenticated = signal(true);
  const user = signal({ sub: 'staff' });
  const refresh = vi.fn();
  const invalidateSchedules = vi.fn();
  const clearSchedules = vi.fn();
  const operational = vi.fn().mockReturnValue(of({ data: { examSession: { id } } }));
  const results = vi.fn().mockReturnValue(of({ data: { examSession: { id, roster: {} } } }));
  const directory = vi.fn().mockReturnValue(of({ data: { examSessions: { nodes: [] } } }));
  const subscribe = vi.fn().mockReturnValue(NEVER);
  const command = (operation: string) => vi.fn().mockReturnValue(of(
    { loading: true, data: undefined },
    { loading: false, data: { [operation]: { examSessionReceipt: receipt } } },
  ));
  const create = command('createExamSession');
  const add = command('addExamSessionEntries');
  const retry = command('retryExamSessionEntries');
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: Auth, useValue: { isAuthenticated, user, session: staff } },
      { provide: FeatureCapabilities, useValue: {
        has: (action: string) => !disabled().includes(action), status: signal('ready'), refresh: vi.fn(),
      } },
      { provide: RefTestCacheUpdater, useValue: { invalidateSchedules, clearSchedules } },
      { provide: PermissionsService, useValue: {
        permissions, refresh, hasPermission: (key: string) => permissions().includes(key),
      } },
      { provide: GetExamSessionGQL, useValue: { fetch: operational } },
      { provide: GetExamSessionResultsGQL, useValue: { fetch: results } },
      { provide: GetExamSessionsGQL, useValue: { fetch: directory } },
      { provide: ExamSessionsInvalidatedGQL, useValue: { subscribe } },
      { provide: CreateExamSessionGQL, useValue: { mutate: create } },
      { provide: AddExamSessionEntriesGQL, useValue: { mutate: add } },
      { provide: RetryExamSessionEntriesGQL, useValue: { mutate: retry } },
    ],
  });
  return { data: TestBed.inject(ExamSessionData), staff, permissions, isAuthenticated, user, refresh, disabled,
    operational, results, directory, subscribe, create, add, retry, invalidateSchedules, clearSchedules };
}

describe('ExamSessionData', () => {
  afterEach(() => vi.useRealTimers());

  it('uses a distinct document without protected selections or score-bearing subscriptions', async () => {
    const { data, results, operational, directory } = setup(ref.ViewExamSessions);
    await data.detail(id, 'opaque==');
    await data.directory(null);
    expect(operational).toHaveBeenCalledWith({
      variables: { id, after: 'opaque==', includeScheduleAction: false },
      fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    });
    expect(directory).toHaveBeenCalledWith(expect.objectContaining({ fetchPolicy: 'no-cache' }));
    expect(results).not.toHaveBeenCalled();
    const operation = print(GetExamSessionDocument);
    // Staff may see the rules in the shared settings, never a participant's grade.
    expect(operation).toMatch(/settings\s*\{[\s\S]*scoringPolicy\s*\{\s*passingPercentage/);
    expect(operation.replace(/scoringPolicy\s*\{[^}]*\}/, '')).not.toMatch(
      /percentage|score|scoringOutcome|scoringPolicy|answerTotal|gradedCount|withdrawnCount|anonymizedCount|sharedQuestionIds|specificQuestionNumbers/i,
    );
    expect(print(ExamSessionsInvalidatedDocument)).toMatch(/refTestsUpdated\s*\{\s*__typename\s*\}/);
  });

  it('keeps the manual creation draft when group access changes and still detects a new viewer', () => {
    const { data, permissions, user } = setup(ref.Create, ref.CreateExamSession, Permissions.ParticipantGroups.View);
    const access = data.accessKey();
    const draft = data.creationAccessKey();
    permissions.update(list => list.filter(grant => grant !== Permissions.ParticipantGroups.View));
    expect(data.accessKey()).not.toBe(access);
    expect(data.creationAccessKey()).toBe(draft);
    user.set({ sub: 'other' });
    expect(data.creationAccessKey()).not.toBe(draft);
  });

  it('preserves the creation draft when the custom scoring grant alone changes', () => {
    const { data, permissions, user } = setup(ref.Create, ref.CreateExamSession, ref.ConfigureScoring);
    const access = data.accessKey();
    const draft = data.creationAccessKey();
    permissions.update(list => list.filter(grant => grant !== ref.ConfigureScoring));
    expect(data.accessKey()).not.toBe(access);
    expect(data.creationAccessKey()).toBe(draft);
    user.set({ sub: 'other' });
    expect(data.creationAccessKey()).not.toBe(draft);
    user.set({ sub: 'staff' });
    permissions.update(list => list.filter(grant => grant !== ref.Create));
    expect(data.creationAccessKey()).not.toBe(draft);
  });

  it('only asks for publication data with the detail grant', async () => {
    const { data, permissions, results } = setup(ref.ViewDetailQuestions);
    await data.detail(id, null);
    expect(results.mock.calls[0][0].variables.includePublication).toBe(false);
    permissions.update(list => [...list, ref.ViewDetail]);
    await data.detail(id, null);
    expect(results.mock.calls[1][0].variables.includePublication).toBe(true);
  });

  it.each(['FEATURE_DISABLED', 'CREATION_DEFAULTS_STALE', 'SETTINGS_UNAVAILABLE', 'REFTEST_SCORING_STALE', 'REFTEST_SCORING_INVALID', 'REFTEST_SCORING_FORBIDDEN',
    'REFTEST_QUESTIONS_INVALID', 'REFTEST_QUESTIONS_MISSING', 'REFTEST_QUESTIONS_UNAVAILABLE',
    'REFTEST_PUBLICATION_STALE', 'REFTEST_PUBLICATION_INVALID', 'REFTEST_PUBLICATION_FORBIDDEN'])(
    'keeps the fixed code %s separate from an unknown transport outcome', async code => {
      const { data, create, invalidateSchedules } = setup(ref.Create, ref.CreateExamSession);
      create.mockReturnValueOnce(throwError(() => new CombinedGraphQLErrors({
        errors: [{ message: 'untrusted text', extensions: { code } }],
      })));
      await expect(data.create(input)).rejects.toEqual(new Error(code));
      expect(data.takeReceipt(id)).toBeNull();
      expect(invalidateSchedules).not.toHaveBeenCalled();
    },
  );

  it('keeps only bounded server decisions for the exact submitted row keys', () => {
    const response = new CombinedGraphQLErrors({
      errors: [{ message: 'untrusted text', extensions: {
        code: 'ROSTER_REVIEW_REQUIRED',
        problems: [
          { code: 'ROSTER_NAMESAKE', positions: [1, 0], other: 'untrusted' },
          { code: 'ROSTER_UNKNOWN', positions: [1] },
          { code: 'ROSTER_SHARED_MAILBOX', positions: [0, 0] },
          { code: 'ROSTER_DUPLICATE', positions: [1] },
          { code: 'ROSTER_INVALID_CONTACT', positions: [0.5] },
          { code: 'ROSTER_INVALID_CONTACT', positions: [2] },
          { code: 'ROSTER_INVALID_CONTACT', positions: ['0'] },
          null,
        ],
      } }],
    });
    const result = rosterRefusal(response, ['row-a', 'row-b']);
    expect(result?.problems).toEqual([{ code: 'ROSTER_NAMESAKE', keys: ['row-b', 'row-a'] }]);
    expect(JSON.stringify(result)).not.toContain('untrusted');
    expect(rosterRefusal(response, ['row-a', 'row-a'])?.problems).toEqual([]);
    expect(rosterRefusal(new Error('GROUP_SELECTION_STALE'), ['row-a'])).toBeNull();
    expect(rosterRefusal(new CombinedGraphQLErrors({
      errors: [...response.errors, { message: 'unknown' }],
    }), ['row-a', 'row-b'])).toBeNull();
  });

  it('carries global server refusals into roster review without inventing affected rows', () => {
    const rows = ['one', 'two'].map((key, index) => ({
      key, position: index + 1, firstName: key, lastName: 'Fixture', email: 'shared@example.invalid',
    }));
    function review(code: string) {
      const refusal = rosterRefusal(new CombinedGraphQLErrors({
        errors: [{ message: 'untrusted', extensions: {
          code: 'ROSTER_REVIEW_REQUIRED', problems: [{ code, positions: [] }],
        } }],
      }), rows.map(row => row.key));
      return reviewRoster({ rows, capacity: 200, server: serverReview(rows, refusal!.problems) });
    }
    expect(review('ROSTER_INVALID_BINDING').blocked).toBe(true);
    expect(review('ROSTER_INVALID_RESOLUTION').canApply).toBe(true);
    expect(review('ROSTER_INVALID_CONTACT').canApply).toBe(false);
  });

  it.each(['GROUP_SELECTION_UNAVAILABLE', 'GROUP_SELECTION_STALE', 'ROSTER_REVIEW_REQUIRED'])(
    'separates grouped refusal %s from receipt replay without retaining raw errors', async code => {
      const { data, create } = setup(ref.Create, ref.CreateExamSession);
      const grouped = { ...input, rows: [
        { rowKey: id, firstName: 'Test', lastName: 'Fixture', email: 'test@example.invalid' },
      ], groupRoster: { bindings: [{ rowKey: id, groupId: crypto.randomUUID(), memberId: crypto.randomUUID(),
        expectedVersion: '1', expectedMemberVersion: '1' }] } };
      create.mockReturnValueOnce(throwError(() => new CombinedGraphQLErrors({
        errors: [{ message: 'untrusted', extensions: {
          code, problems: [{ code: 'ROSTER_INVALID_CONTACT', positions: [0] }],
        } }],
      })));
      const error: unknown = await data.create(grouped).catch(reason => reason);
      expect(error).toBeInstanceOf(RosterRefusal);
      expect(error).toMatchObject({
        code, problems: code === 'ROSTER_REVIEW_REQUIRED' ? [{ code: 'ROSTER_INVALID_CONTACT', keys: [id] }] : [],
      });
      expect(JSON.stringify(error)).not.toContain('untrusted');
      expect(data.takeReceipt(id)).toBeNull();
      expect(create).toHaveBeenCalledOnce();
    },
  );

  it.each([401, 403])('clears access on Apollo HTTP statusCode %s', async statusCode => {
    const { data, create, refresh } = setup(ref.Create, ref.CreateExamSession);
    create.mockReturnValueOnce(throwError(() => ({ statusCode, bodyText: 'untrusted' })));
    await expect(data.create(input)).rejects.toEqual(new Error('EXAM_SESSION_DENIED'));
    expect(refresh).toHaveBeenCalledOnce();
    expect(create).toHaveBeenCalledOnce();
  });

  it('keeps only the exact question refusal codes out of lost-response recovery', async () => {
    const { data, create } = setup(ref.Create, ref.CreateExamSession);
    create.mockReturnValueOnce(throwError(() => new Error('REFTEST_QUESTIONS_MISSING')));
    await expect(data.create(input)).rejects.toEqual(new Error('EXAM_SESSION_RETRYABLE'));
    create.mockReturnValueOnce(throwError(() => new CombinedGraphQLErrors({
      errors: [{ message: 'untrusted text', extensions: { code: 'REFTEST_QUESTIONS_UNKNOWN' } }],
    })));
    await expect(data.create(input, true)).rejects.toEqual(new Error('EXAM_SESSION_RETRYABLE'));
    await expect(data.create(input, true)).resolves.toEqual(receipt);
    for (const [request] of create.mock.calls) expect(request.variables.input).toBe(input);
  });

  it('keeps the original request available after a lost response and unrelated grant changes', async () => {
    const { data, permissions, create } = setup(ref.Create, ref.CreateExamSession, Permissions.Templates.View);
    const identity = data.creationAccessKey();
    const access = data.accessKey();
    create.mockReturnValueOnce(throwError(() => new Error('interrupted')));
    await expect(data.create(input)).rejects.toThrow('EXAM_SESSION_RETRYABLE');
    permissions.update(list => list.filter(grant => grant !== Permissions.Templates.View));
    TestBed.tick();
    expect(data.creationAccessKey()).toBe(identity);
    expect(data.accessKey()).not.toBe(access);
    await expect(data.create(input, true)).resolves.toEqual(receipt);
    expect(create).toHaveBeenCalledTimes(2);
    for (const [request] of create.mock.calls) expect(request.variables.input).toBe(input);
  });

  it('accepts a confirmed receipt if only the scoring grant changed in flight', async () => {
    const { data, permissions, create } = setup(ref.Create, ref.CreateExamSession, ref.ConfigureScoring);
    const response = new Subject<unknown>();
    create.mockReturnValueOnce(response);
    const pending = data.create(input);
    permissions.update(list => list.filter(grant => grant !== ref.ConfigureScoring));
    TestBed.tick();
    response.next({ data: { createExamSession: { examSessionReceipt: receipt } } });
    await expect(pending).resolves.toEqual(receipt);
    expect(data.takeReceipt(id)).toEqual(receipt);
  });

  it('does not transfer a receipt across an identity change after the acknowledgement', async () => {
    const { data, user, invalidateSchedules } = setup(ref.Create, ref.CreateExamSession);
    invalidateSchedules.mockImplementationOnce(() => user.set({ sub: 'other' }));
    await expect(data.create(input)).rejects.toThrow('EXAM_SESSION_DENIED');
    expect(data.takeReceipt(id)).toBeNull();
  });

  it('only asks for the protected action with the separate live session grant', async () => {
    const { data, results, permissions, operational } = setup(ref.RescheduleExamSession);
    await data.detail(id, null);
    expect(operational.mock.calls[0][0].variables.includeScheduleAction).toBe(true);
    permissions.set([ref.ViewList, ref.ViewExamSession, ref.ViewDetail, ref.RescheduleExamSession]);
    await data.detail(id, null);
    expect(results.mock.calls[0][0].variables.includeScheduleAction).toBe(true);
    permissions.set([ref.ViewList, ref.ViewExamSession, ref.ViewDetail, ref.Reschedule]);
    await data.detail(id, null);
    expect(results.mock.calls[1][0].variables.includeScheduleAction).toBe(false);
  });

  it.each([ref.ViewDetail, ref.ViewDetailQuestions])('requires current result access via %s', async grant => {
    const { data, results, permissions, operational } = setup(grant);
    await data.detail(id, null);
    expect(results).toHaveBeenCalledWith(expect.objectContaining({ fetchPolicy: 'no-cache' }));
    permissions.set([ref.ViewList, ref.ViewExamSession]);
    await data.detail(id, null);
    expect(operational).toHaveBeenCalledOnce();
    expect(results).toHaveBeenCalledOnce();
  });

  it('cancels a late result on sign-out and checks command grants before sending', async () => {
    const { data, isAuthenticated, results, create, add, retry } = setup(ref.ViewDetail, ref.Create);
    await expect(data.create(input)).rejects.toThrow('EXAM_SESSION_DENIED');
    await expect(data.add({ ...input, sessionId: id, expectedVersion: 1 })).rejects.toThrow('EXAM_SESSION_DENIED');
    await expect(data.retry({ ...input, sessionId: id })).rejects.toThrow('EXAM_SESSION_DENIED');
    for (const send of [create, add, retry]) expect(send).not.toHaveBeenCalled();
    results.mockReturnValue(NEVER);
    const response = expect(data.detail(id, null)).rejects.toThrow('EXAM_SESSION_DENIED');
    isAuthenticated.set(false);
    TestBed.tick();
    await response;
    expect(data.accessKey()).toBe('');
  });

  it('transfers only the matching receipt once and clears it when the staff principal changes', async () => {
    const { data, create, user, permissions } = setup(ref.Create, ref.CreateExamSession);
    await data.create(input);
    expect(create).toHaveBeenCalledWith({ variables: { input }, fetchPolicy: 'no-cache' });
    permissions.update(p => [...p].reverse());
    expect(data.takeReceipt(id)).toEqual(receipt);
    expect(data.takeReceipt(id)).toBeNull();
    await data.create(input);
    user.set({ sub: 'another' });
    expect(data.takeReceipt(id)).toBeNull();
  });

  it('refreshes navigation data once per receipt and skips the initial Apollo loading emission', async () => {
    const { data, invalidateSchedules } = setup(
      ref.Create, ref.CreateExamSession, ref.AddExamSessionEntries, ref.RetryExamSessionEntries,
    );
    await expect(data.create(input)).resolves.toEqual(receipt);
    await expect(data.add({ ...input, sessionId: id, expectedVersion: 1 })).resolves.toEqual(receipt);
    await expect(data.retry({ ...input, sessionId: id })).resolves.toEqual(receipt);
    expect(invalidateSchedules).toHaveBeenCalledTimes(3);
  });

  it('never exposes error bodies, distinguishes conflicts and refreshes denied permissions', async () => {
    const { data, add, retry, refresh } = setup(ref.Create, ref.AddExamSessionEntries, ref.RetryExamSessionEntries);
    const variables = { requestId: input.requestId, sessionId: id, expectedVersion: 1, rows: [] };
    const failure = (code: string) => throwError(() => new CombinedGraphQLErrors({
      errors: [{ message: 'untrusted text', extensions: { code } }],
    }));
    add.mockReturnValueOnce(failure('EXAM_SESSION_STALE'));
    await expect(data.add(variables)).rejects.toEqual(new Error('EXAM_SESSION_STALE'));
    for (const code of ['EXAM_SESSION_WINDOW_CLOSED', 'REFTEST_SCHEDULE_INVALID']) {
      add.mockReturnValueOnce(failure(code));
      await expect(data.add(variables)).rejects.toEqual(new Error(code));
    }
    retry.mockReturnValueOnce(throwError(() => new Error('untrusted text')));
    await expect(data.retry(variables)).rejects.toEqual(new Error('EXAM_SESSION_RETRYABLE'));
    retry.mockReturnValueOnce(failure('AUTH_NOT_AUTHORIZED'));
    await expect(data.retry(variables)).rejects.toEqual(new Error('EXAM_SESSION_DENIED'));
    expect(refresh).toHaveBeenCalledOnce();
    for (const send of [add, retry]) expect(send).toHaveBeenCalledWith({
      variables: { input: variables }, fetchPolicy: 'no-cache',
    });
  });

  it('revalidates active staff queries on a scoring grant change and clears without refetch on sign-out', () => {
    const { permissions, isAuthenticated, clearSchedules } = setup(ref.ViewDetail);
    TestBed.tick();
    permissions.update(list => [...list, ref.ConfigureScoring]);
    TestBed.tick();
    expect(clearSchedules).toHaveBeenLastCalledWith(true);
    isAuthenticated.set(false);
    TestBed.tick();
    expect(clearSchedules).toHaveBeenLastCalledWith(false);
  });

  it('coalesces updates, reconciles once on verified return and stops on permission loss', () => {
    vi.useFakeTimers();
    const { data, staff, permissions, subscribe, invalidateSchedules, clearSchedules } = setup();
    const events = new Subject<unknown>();
    subscribe.mockReturnValue(events);
    vi.spyOn(TestBed.inject(Router), 'url', 'get').mockReturnValue('/exam-sessions/' + id);
    TestBed.tick();
    expect(subscribe).toHaveBeenCalledWith({ fetchPolicy: 'no-cache' });
    events.next({ data: { refTestsUpdated: { __typename: 'ExamSessionRescheduled' } } });
    events.next({ data: { refTestsUpdated: { __typename: 'RefTestRescheduled' } } });
    expect(invalidateSchedules).toHaveBeenCalledTimes(2);
    vi.advanceTimersByTime(499);
    expect(data.invalidated()).toBe(0);
    vi.advanceTimersByTime(1);
    expect(data.invalidated()).toBe(1);
    window.dispatchEvent(new Event('focus'));
    window.dispatchEvent(new Event('online'));
    expect(data.invalidated()).toBe(1);
    staff.pause();
    expect(events.observed).toBe(false);
    staff.resume();
    staff.resume();
    expect(data.invalidated()).toBe(2);
    expect(invalidateSchedules).toHaveBeenCalledTimes(3);
    permissions.set([]);
    TestBed.tick();
    expect(events.observed).toBe(false);
    expect(clearSchedules).toHaveBeenCalledOnce();
  });

  it('stops fallback polling while suspended, reconciles once and never restarts after retirement', () => {
    vi.useFakeTimers();
    const { data, staff, disabled, invalidateSchedules, clearSchedules } = setup();
    vi.spyOn(TestBed.inject(Router), 'url', 'get').mockReturnValue('/exam-sessions/' + id);
    disabled.set(['StaffLiveUpdates']);
    TestBed.tick();
    expect(data.manualUpdates()).toBe(true);
    staff.pause();
    vi.advanceTimersByTime(65_000);
    expect(data.invalidated()).toBe(0);
    staff.resume();
    staff.resume();
    expect(data.invalidated()).toBe(1);
    expect(invalidateSchedules).toHaveBeenCalledOnce();
    staff.retire();
    staff.resume();
    TestBed.tick();
    vi.advanceTimersByTime(65_000);
    expect(data.invalidated()).toBe(1);
    expect(data.manualUpdates()).toBe(false);
    expect(clearSchedules).not.toHaveBeenCalled();
    expect(invalidateSchedules).toHaveBeenCalledOnce();
  });

  it('releases pending receipts, cancels roster requests and ignores late replies on retirement', async () => {
    const { data, staff, results, create, invalidateSchedules, refresh, clearSchedules } =
      setup(ref.ViewDetail, ref.Create, ref.CreateExamSession);
    await data.create(input);
    const response = new Subject<unknown>();
    results.mockReturnValueOnce(response);
    create.mockReturnValueOnce(response);
    const read = expect(data.detail(id, null)).rejects.toThrow('EXAM_SESSION_DENIED');
    const write = expect(data.create(input)).rejects.toThrow('EXAM_SESSION_DENIED');
    expect(response.observed).toBe(true);
    staff.retire();
    expect(response.observed).toBe(false);
    response.next({ data: { createExamSession: { examSessionReceipt: receipt } } });
    response.complete();
    await Promise.all([read, write]);
    TestBed.tick();
    expect(data.accessKey()).toBe('');
    expect(data.creationAccessKey()).toBe('');
    expect(data.takeReceipt(id)).toBeNull();
    expect(invalidateSchedules).toHaveBeenCalledOnce();
    expect(clearSchedules).not.toHaveBeenCalled();
    expect(refresh).not.toHaveBeenCalled();
  });

  it('switches to visible-page refresh on loss of live updates and revalidates on return', () => {
    vi.useFakeTimers();
    const { data, disabled, subscribe } = setup();
    const events = new Subject<unknown>();
    subscribe.mockReturnValue(events);
    vi.spyOn(TestBed.inject(Router), 'url', 'get').mockReturnValue('/exam-sessions/' + id);
    const visibility = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible');
    TestBed.tick();
    expect(events.observed).toBe(true);
    disabled.set(['StaffLiveUpdates']);
    TestBed.tick();
    expect(events.observed).toBe(false);
    expect(data.invalidated()).toBe(1);
    expect(data.manualUpdates()).toBe(true);
    vi.advanceTimersByTime(30_000);
    expect(data.invalidated()).toBe(2);
    visibility.mockReturnValue('hidden');
    vi.advanceTimersByTime(30_000);
    expect(data.invalidated()).toBe(2);
    visibility.mockRestore();
    disabled.set([]);
    TestBed.tick();
    expect(data.invalidated()).toBe(3);
    expect(data.manualUpdates()).toBe(false);
    expect(subscribe).toHaveBeenCalledTimes(2);
    expect(events.observed).toBe(true);
    events.complete();
    expect(data.manualUpdates()).toBe(true);
    expect(data.invalidated()).toBe(4);
    expect(subscribe).toHaveBeenCalledTimes(2);
  });
});
