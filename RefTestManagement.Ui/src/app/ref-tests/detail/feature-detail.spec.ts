import { DestroyRef, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { visit } from 'graphql';
import { BehaviorSubject, of, Subject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  ExtendRefTestTimeGQL, GetRefTestByIdGQL, RefTestUpdatedGQL, RegenerateRefTestTokenGQL,
  ResetRefTestsGQL, ReviveRefTestsGQL, SendRefTestInvitationsGQL, SendRefTestResultsGQL,
  UpdateRefTestConfigurationDocument, UpdateRefTestConfigurationGQL, UpdateRefTestDetailsGQL,
  UpdateRefTestNotificationSettingsGQL,
} from '../../../../graphql/generated';
import { PermissionsService } from '../../auth/services/permissions';
import { ErrorReporter } from '../../services/error-reporter';
import { FeatureCapabilities } from '../../services/feature-capabilities';
import { RefTestCacheUpdater } from '../services/ref-test-cache-updater';
import { RefTestDetailData } from './services/ref-test-detail-data';

describe('Staff detail capabilities', () => {
  const disabled = signal<string[]>([]);
  const features = { has: (action: string) => !disabled().includes(action), refresh: vi.fn() };
  const snapshot = {
    __typename: 'RefTest', id: 'target', invitationSent: true, sendResultsAutomatically: true,
    questions: [{ number: '1' }], selectedAnswerIds: ['selection'], percentage: 80,
  };
  const response = { data: { refTest: snapshot }, loading: false };
  const cache = {
    revision: signal(1), readRevision: () => 1,
    clearSchedules: vi.fn(), invalidateSchedules: vi.fn(), refreshActiveDetail: vi.fn(),
    setDetailQueryLoading: vi.fn(), replayPendingEvents: vi.fn(), updateCacheFromSubscription: vi.fn(() => true),
  };
  const mutate = vi.fn();
  const subscribe = vi.fn();
  const watch = vi.fn();
  const navigate = vi.fn();
  let detail: RefTestDetailData;
  let destroy: DestroyRef;
  let events: Subject<unknown>;
  let reads: BehaviorSubject<unknown>;

  beforeEach(() => {
    vi.clearAllMocks();
    disabled.set([]);
    reads = new BehaviorSubject<unknown>(response);
    events = new Subject();
    subscribe.mockReturnValue(events);
    watch.mockImplementation(() => ({ valueChanges: reads.asObservable(), getCurrentResult: () => response }));
    TestBed.configureTestingModule({
      providers: [
        RefTestDetailData,
        { provide: FeatureCapabilities, useValue: features },
        { provide: PermissionsService, useValue: { hasPermission: () => true } },
        { provide: Router, useValue: { navigate } },
        { provide: ErrorReporter, useValue: { report: vi.fn() } },
        { provide: RefTestCacheUpdater, useValue: cache },
        { provide: GetRefTestByIdGQL, useValue: { watch } },
        { provide: RefTestUpdatedGQL, useValue: { subscribe } },
        ...[ExtendRefTestTimeGQL, RegenerateRefTestTokenGQL, ResetRefTestsGQL, ReviveRefTestsGQL,
          SendRefTestInvitationsGQL, SendRefTestResultsGQL, UpdateRefTestConfigurationGQL,
          UpdateRefTestDetailsGQL, UpdateRefTestNotificationSettingsGQL].map(provide => ({ provide, useValue: { mutate } })),
      ],
    });
    detail = TestBed.inject(RefTestDetailData);
    destroy = TestBed.inject(DestroyRef);
    detail.setRefTestId('target');
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  it('immediately masks the previous response, stops the old watch and strips both fields even on a cache hit', () => {
    TestBed.tick();
    expect(detail.refTestData().selectedAnswerIds).toEqual(['selection']);
    expect(watch).toHaveBeenCalledWith(expect.objectContaining({
      fetchPolicy: 'no-cache', variables: expect.objectContaining({ skipQuestions: false }),
    }));
    const stale = reads;
    reads = new BehaviorSubject<unknown>(response);
    disabled.set(['StaffQuestionReview', 'MoveAttemptWindow']);
    expect(detail.refTestData()).toBeUndefined();
    TestBed.tick();
    expect(stale.observed).toBe(false);
    expect(cache.clearSchedules).toHaveBeenCalled();
    expect(watch).toHaveBeenLastCalledWith(expect.objectContaining({
      variables: { id: 'target', skipQuestions: true, includeScheduleAction: false },
      fetchPolicy: 'network-only',
    }));
    expect(detail.refTestData().questions).toBeUndefined();
    expect(detail.refTestData().selectedAnswerIds).toBeUndefined();
    expect(detail.refTestData().percentage).toBe(80);
    reads.error(new Error('failed'));
    expect(detail.refTestData()).toBeUndefined();
    expect(navigate).toHaveBeenCalledWith(['/ref-tests']);
  });

  it('avoids a forbidden subscription, refreshes visibly, and does not reconnect on termination', () => {
    vi.useFakeTimers();
    disabled.set(['StaffLiveUpdates']);
    const sub = TestBed.runInInjectionContext(() => detail.subscribeToRefTestUpdates(destroy).subscribe());
    TestBed.tick();
    expect(subscribe).not.toHaveBeenCalled();
    expect(detail.manualUpdates()).toBe(true);
    const visibility = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden');
    try {
      vi.advanceTimersByTime(30_000);
      expect(cache.refreshActiveDetail).not.toHaveBeenCalled();
      visibility.mockReturnValue('visible');
      vi.advanceTimersByTime(30_000);
      expect(cache.refreshActiveDetail).toHaveBeenCalledOnce();
      disabled.set([]);
      TestBed.tick();
      expect(events.observed).toBe(true);
      events.error(new Error('disconnected'));
      expect(detail.manualUpdates()).toBe(true);
      vi.advanceTimersByTime(30_000);
      expect(subscribe).toHaveBeenCalledOnce();
      expect(cache.refreshActiveDetail).toHaveBeenCalledTimes(2);
      sub.unsubscribe();
      vi.advanceTimersByTime(30_000);
      expect(cache.refreshActiveDetail).toHaveBeenCalledTimes(2);
    } finally {
      visibility.mockRestore();
    }
  });

  it('refreshes an uncached question watch after a delivery event', () => {
    TestBed.runInInjectionContext(() => detail.subscribeToRefTestUpdates(destroy).subscribe());
    TestBed.tick();
    events.next({ data: { refTestUpdated: { __typename: 'RefTestResultSent', id: 'target' } } });
    expect(cache.refreshActiveDetail).toHaveBeenCalledOnce();
  });

  it('drops the detail immediately on deletion even when a refresh is pending', () => {
    TestBed.runInInjectionContext(() => detail.subscribeToRefTestUpdates(destroy).subscribe());
    TestBed.tick();
    events.next({ data: { refTestUpdated: { __typename: 'RefTestDeleted', id: 'target' } } });
    expect(detail.refTestData()).toBeUndefined();
    reads.next(response);
    expect(detail.refTestData()).toBeUndefined();
    expect(navigate).toHaveBeenCalledWith(['/ref-tests']);
  });

  it('confirms configuration changes without resolving the protected question or answer fields', () => {
    const fields: string[] = [];
    visit(UpdateRefTestConfigurationDocument, {
      Field(node) { fields.push(node.name.value); },
    });
    expect(fields).toEqual(expect.arrayContaining(['refTest', 'id', 'numberOfQuestions', 'maxTimeInMinutes', 'errors']));
    expect(fields.filter(field => ['questions', 'answers', 'isCorrect', 'selectedAnswerIds'].includes(field))).toEqual([]);
    disabled.set(['ChangeConfiguration']);
    TestBed.tick();
    const onError = vi.fn();
    detail.updateRefTestConfiguration(
      { id: 'target', title: { id: 'title' }, numberOfQuestions: 20, maxTimeInMinutes: 45 },
      destroy, { onError },
    );
    expect(mutate).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledOnce();
  });

  it('allows ordinary edits, opt-outs and refreshes without question access or notification enrollment', () => {
    disabled.set(['StaffQuestionReview', 'ChooseQuestions', 'RedrawQuestions', 'NewAutoResults',
      'ChangeNotifications', 'DispatchInvitations', 'RotateLink']);
    TestBed.tick();
    const input = { id: 'target', title: { id: 'title' }, numberOfQuestions: 20, maxTimeInMinutes: 45 };
    mutate.mockReturnValueOnce(of({ data: { updateRefTestConfiguration: { refTest: snapshot } } }))
      .mockReturnValueOnce(of({ data: { updateRefTestNotificationSettings: { refTest: snapshot } } }))
      .mockReturnValueOnce(of({ data: { updateRefTestDetails: { refTest: snapshot } } }));
    detail.updateRefTestConfiguration(input, destroy);
    expect(mutate).toHaveBeenCalledWith({ variables: { input }, fetchPolicy: 'no-cache' });
    detail.updateRefTestNotificationSettings({ id: 'target', sendResultsAutomatically: false }, destroy);
    detail.editParticipantDetails({ id: 'target', firstName: '', lastName: '', email: '' }, destroy);
    expect(cache.refreshActiveDetail).toHaveBeenCalledTimes(2);
    expect(cache.invalidateSchedules).toHaveBeenCalledOnce();
    detail.updateRefTestConfiguration({ ...input, randomQuestions: true }, destroy);
    detail.updateRefTestConfiguration({ ...input, specificQuestionNumbers: ['1'] }, destroy);
    detail.updateRefTestNotificationSettings({ id: 'target', sendInvitationsAutomatically: true }, destroy);
    expect(mutate).toHaveBeenCalledTimes(3);
  });

  it('blocks stale optional commands at the detail service before invoking GraphQL', () => {
    disabled.set(['RequestResults', 'DispatchInvitations', 'GrantExtraTime', 'HardReset', 'SoftReset', 'Revive']);
    TestBed.tick();
    const onError = vi.fn();
    detail.regenerateRefTestToken({ refTestId: 'target' }, destroy, { onError });
    detail.sendInvitations(destroy, { onError });
    detail.sendResults(destroy, { onError }, 'request');
    detail.extendRefTestTime({ id: 'target', additionalMinutes: 5 }, destroy, { onError });
    detail.resetRefTests({ regenerateToken: false, resetType: 'SOFT' }, destroy, { onError });
    detail.reviveRefTests(destroy, { onError });
    expect(onError).toHaveBeenCalledTimes(6);
    expect(onError).toHaveBeenCalledWith(new Error('FEATURE_DISABLED'));
    expect(mutate).not.toHaveBeenCalled();
  });
});
