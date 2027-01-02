import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { TranslateService } from '@ngx-translate/core';
import { of, Subject, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  CompleteRefTestGQL,
  GetRefTestByTokenGQL,
  RefTestSessionLockGQL,
  RefTestTimeExtendedGQL,
  SaveRefTestProgressGQL,
  StartRefTestGQL,
  WithdrawConsentGQL,
} from '../../../../../graphql/generated';
import { type NoticeRecheckReason, REF_TEST_RECHECK, refTestStartIntent } from '../../ref-test-token-state';
import { RefTestFacade } from './ref-test.facade';
import { RefTestStore } from './ref-test.store';

describe('RefTestFacade', () => {
  const sessionToken = 'rts1.session-token';
  const noticeReceiptId = 'synthetic-receipt';
  let facade: RefTestFacade;
  let store: RefTestStore;
  let withdrawalMutation: ReturnType<typeof vi.fn>;
  let completeMutation: ReturnType<typeof vi.fn>;
  let saveProgressMutation: ReturnType<typeof vi.fn>;
  let getRefTestByTokenFetch: ReturnType<typeof vi.fn>;
  let startMutation: ReturnType<typeof vi.fn>;
  let sessionLock: ReturnType<typeof vi.fn>;
  let navigate: ReturnType<typeof vi.fn>;
  let startRequested: boolean;
  let lockEvents: Subject<unknown>;
  let extensionEvents: Subject<unknown>;

  const running = {
    id: 'ref-test',
    numberOfQuestions: 1,
    __typename: 'ParticipantRefTest',
    status: 'IN_PROGRESS',
    availability: 'RUNNING',
    startedAt: '2027-02-18T07:59:00Z',
    startBeforeUtc: '2027-02-18T08:00:00Z',
    serverTimeUtc: '2027-02-18T08:09:00Z',
    maxTimeInMinutes: 30,
    currentQuestionIndex: null,
    selectedAnswerIds: [],
    questions: [{
      id: 'question-1', phrase: { en: 'Question' },
      answers: [{ id: 'answer-1', phrase: { en: 'Answer' } }],
    }],
  };
  const ready = {
    id: running.id,
    __typename: 'ParticipantRefTest',
    status: 'PENDING',
    availability: 'READY',
    serverTimeUtc: '2027-02-18T07:59:00Z',
    startBeforeUtc: running.startBeforeUtc,
    questions: [],
  };
  const acquired = { data: { refTestSessionLock: { status: 'ACQUIRED' } } };
  const blocked = { data: { refTestSessionLock: { status: 'BLOCKED' } } };

  beforeEach(() => {
    completeMutation = vi.fn().mockReturnValue(
      of({
        data: {
          completeRefTest: {
            participantRefTest: null,
          },
        },
      }),
    );
    saveProgressMutation = vi.fn().mockReturnValue(
      of({
        data: {
          saveRefTestProgress: {
            participantRefTest: {
              id: 'ref-test',
              currentQuestionIndex: 0,
              selectedAnswerIds: ['answer-1'],
            },
          },
        },
      }),
    );
    withdrawalMutation = vi.fn().mockReturnValue(
      of({
        data: {
          withdrawConsent: {
            boolean: true,
            errors: [],
          },
        },
      }),
    );
    getRefTestByTokenFetch = vi.fn().mockReturnValue(of({ data: { refTestByToken: running } }));
    startRequested = false;
    navigate = vi.fn().mockResolvedValue(true);
    lockEvents = new Subject();
    extensionEvents = new Subject();
    sessionLock = vi.fn(() => lockEvents);
    startMutation = vi.fn().mockReturnValue(of({
      data: { startRefTest: { participantRefTest: running, errors: [] } },
    }));

    TestBed.configureTestingModule({
      providers: [
        RefTestStore,
        RefTestFacade,
        { provide: TranslateService, useValue: { currentLang: () => 'en' } },
        { provide: Router, useValue: {
          currentNavigation: () => ({ extras: { info: startRequested ? refTestStartIntent(noticeReceiptId) : undefined } }),
          lastSuccessfulNavigation: () => null,
          navigate,
        } },
        { provide: StartRefTestGQL, useValue: { mutate: startMutation } },
        { provide: CompleteRefTestGQL, useValue: { mutate: completeMutation } },
        { provide: GetRefTestByTokenGQL, useValue: { fetch: getRefTestByTokenFetch } },
        { provide: SaveRefTestProgressGQL, useValue: { mutate: saveProgressMutation } },
        { provide: RefTestTimeExtendedGQL, useValue: { subscribe: () => extensionEvents } },
        { provide: RefTestSessionLockGQL, useValue: { subscribe: sessionLock } },
        { provide: WithdrawConsentGQL, useValue: { mutate: withdrawalMutation } },
      ],
    });

    facade = TestBed.inject(RefTestFacade);
    store = TestBed.inject(RefTestStore);
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  function expectRetryOnWelcome(reason?: NoticeRecheckReason) {
    expect(store.startRefused()).toBe(true);
    expect(store.startTime()).toBeNull();
    expect(store.questions()).toEqual([]);
    expect(store.token()).toBe('');
    expect(navigate).toHaveBeenCalledWith(['/ref-test/welcome'], {
      replaceUrl: true,
      state: { refTestSessionToken: sessionToken },
      info: reason ? { kind: REF_TEST_RECHECK, reason } : REF_TEST_RECHECK,
    });
  }

  it.each([
    ['a later opening', { ...ready, availability: 'WAITING' }],
    ['a cutoff that has moved earlier', { ...ready, availability: 'CLOSED' }],
    ['an expired session', { __typename: 'RefTestNotFoundError' }],
    ['an elapsed start deadline before the expiry scan', { __typename: 'RefTestExpiredError' }],
    ['a closed running attempt', { ...running, availability: 'CLOSED' }],
  ])('rechecks %s on welcome without requesting the session lock', (_, refTestByToken) => {
    startRequested = true;
    getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken } }));
    facade.acquireSessionAndStart(sessionToken);
    expect(sessionLock).not.toHaveBeenCalled();
    expect(startMutation).not.toHaveBeenCalled();
    expectRetryOnWelcome();
  });

  it('does not replay the Start click on a direct visit to a pending session', () => {
    getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: ready } }));
    facade.acquireSessionAndStart(sessionToken);
    expect(sessionLock).not.toHaveBeenCalled();
    expectRetryOnWelcome();
  });

  it('ignores a stale loading emission before requesting any lock or start', () => {
    startRequested = true;
    const response = new Subject<unknown>();
    getRefTestByTokenFetch.mockReturnValue(response);
    facade.acquireSessionAndStart(sessionToken);
    response.next({ loading: true, data: { refTestByToken: ready } });
    expect(sessionLock).not.toHaveBeenCalled();
    response.next({ data: { refTestByToken: { ...ready, availability: 'WAITING' } } });
    expect(sessionLock).not.toHaveBeenCalled();
    expectRetryOnWelcome();
  });

  it('waits for the lock and server start before revealing questions or starting the clock', () => {
    startRequested = true;
    const response = new Subject<unknown>();
    getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: ready } }));
    startMutation.mockReturnValue(response);
    facade.acquireSessionAndStart(sessionToken);
    facade.acquireSessionAndStart(sessionToken);
    expect(getRefTestByTokenFetch).toHaveBeenCalledWith({
      variables: { token: sessionToken }, fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    });
    expect(sessionLock).toHaveBeenCalledOnce();
    expect(startMutation).not.toHaveBeenCalled();
    lockEvents.next(acquired);
    lockEvents.next(acquired);
    expect(startMutation).toHaveBeenCalledOnce();
    expect(startMutation).toHaveBeenCalledWith({
      variables: { input: { token: sessionToken, noticeReceiptId } },
      fetchPolicy: 'no-cache', useMutationLoading: false,
    });
    expect(store.startTime()).toBeNull();
    expect(store.questions()).toEqual([]);
    response.next({ data: { startRefTest: { participantRefTest: running } } });
    expect(store.startTime()?.getTime()).toBe(Date.parse(running.startedAt));
    expect(store.questions()).toHaveLength(1);
    expect(store.startRefused()).toBe(false);
    expect(navigate).not.toHaveBeenCalled();
  });

  it.each(['RefTestValidationError', 'InvalidRefTestStatusError', 'RefTestExpiredError'])(
    'releases the acquired lock when the server refuses a start with %s',
    (__typename) => {
      startRequested = true;
      getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: ready } }));
      startMutation.mockReturnValue(of({
        data: { startRefTest: { participantRefTest: null, errors: [{ __typename }] } },
      }));
      facade.acquireSessionAndStart(sessionToken);
      lockEvents.next(acquired);
      expect(lockEvents.observed).toBe(false);
      expect(extensionEvents.observed).toBe(false);
      expectRetryOnWelcome();
    },
  );

  it('resumes without a receipt when another tab started the exam before the lookup', () => {
    startRequested = true;
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(acquired);
    expect(startMutation).toHaveBeenCalledWith({
      variables: { input: { token: sessionToken } }, fetchPolicy: 'no-cache', useMutationLoading: false,
    });
    expect(store.startTime()?.getTime()).toBe(Date.parse(running.startedAt));
  });

  it.each([
    ['PrivacyNoticeChangedError', 'changed'],
    ['PrivacyNoticeUnavailableError', 'unavailable'],
  ] as const)('releases the lock and returns only a safe reason on %s', (__typename, reason) => {
    startRequested = true;
    getRefTestByTokenFetch.mockReturnValue(read(ready));
    startMutation.mockReturnValue(of({
      data: { startRefTest: { participantRefTest: null, errors: [{ __typename, message: 'ignored' }] } },
    }));
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(acquired);
    lockEvents.complete();
    expect(lockEvents.observed).toBe(false);
    expect(extensionEvents.observed).toBe(false);
    expect(getRefTestByTokenFetch).toHaveBeenCalledOnce();
    expect(navigate).toHaveBeenCalledOnce();
    expectRetryOnWelcome(reason);
  });

  it('releases the lock if the start response and its reconciliation were lost', () => {
    startMutation.mockReturnValue(throwError(() => new Error('unavailable')));
    getRefTestByTokenFetch.mockReturnValueOnce(read(running))
      .mockReturnValueOnce(throwError(() => new Error('unavailable')));
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(acquired);
    expect(lockEvents.observed).toBe(false);
    expect(getRefTestByTokenFetch).toHaveBeenCalledTimes(2);
    expectRetryOnWelcome('uncertain');
  });

  it('reconciles an uncertain start under the same lock without a second write or a new timer', () => {
    startRequested = true;
    const lookup = new Subject<unknown>();
    getRefTestByTokenFetch.mockReturnValueOnce(read(ready)).mockReturnValueOnce(lookup);
    startMutation.mockReturnValue(throwError(() => new Error('lost')));
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(acquired);
    expect(store.startTime()).toBeNull();
    expect(store.questions()).toEqual([]);
    expect(getRefTestByTokenFetch).toHaveBeenLastCalledWith({
      variables: { token: sessionToken }, fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    });
    lookup.next({ data: { refTestByToken: { ...running, selectedAnswerIds: ['answer-1'] } } });
    expect(store.startTime()?.getTime()).toBe(Date.parse(running.startedAt));
    expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
    expect(lockEvents.observed).toBe(true);
    expect(extensionEvents.observed).toBe(true);
    expect(sessionLock).toHaveBeenCalledOnce();
    expect(startMutation).toHaveBeenCalledOnce();
    expect(navigate).not.toHaveBeenCalled();
  });

  it.each([
    ['still pending', ready], ['a different exam', { ...running, id: 'other' }],
    ['missing the clock', { ...running, serverTimeUtc: null }],
  ])('does not replay the click when the recheck shows %s', (_, snapshot) => {
    startRequested = true;
    getRefTestByTokenFetch.mockReturnValueOnce(read(ready)).mockReturnValueOnce(read(snapshot));
    startMutation.mockReturnValue(of({ error: new Error('unavailable') }));
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(acquired);
    expect(lockEvents.observed).toBe(false);
    expect(getRefTestByTokenFetch).toHaveBeenCalledTimes(2);
    expect(startMutation).toHaveBeenCalledOnce();
    expectRetryOnWelcome('uncertain');
  });

  it('restores a completed exam when the start reply is missing', () => {
    startRequested = true;
    getRefTestByTokenFetch.mockReturnValueOnce(read(ready)).mockReturnValueOnce(read(released));
    startMutation.mockReturnValue(of({ data: null }));
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(acquired);
    expect(lockEvents.observed).toBe(false);
    expect(store.completed()).toBe(true);
    expect(store.startTime()).toBeNull();
    expect(startMutation).toHaveBeenCalledOnce();
    expect(navigate).not.toHaveBeenCalled();
  });

  it('cancels the uncertain start lookup when the lease is lost', () => {
    startRequested = true;
    const lookup = new Subject<unknown>();
    getRefTestByTokenFetch.mockReturnValueOnce(read(ready)).mockReturnValueOnce(lookup);
    startMutation.mockReturnValue(of({ data: null }));
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(acquired);
    expect(lookup.observed).toBe(true);
    lockEvents.complete();
    expect(lookup.observed).toBe(false);
    lookup.next({ data: { refTestByToken: running } });
    expect(startMutation).toHaveBeenCalledOnce();
    expectRetryOnWelcome('uncertain');
  });

  it('does not redirect a competing tab into another start request', () => {
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(blocked);
    expect(store.error()).toBe('session_already_active');
    expect(store.loading()).toBe(false);
    expect(store.startRefused()).toBe(true);
    expect(startMutation).not.toHaveBeenCalled();
    expect(navigate).not.toHaveBeenCalled();
  });

  it('distinguishes a credential retired during lock acquisition from a competing tab', () => {
    startRequested = true;
    getRefTestByTokenFetch.mockReturnValueOnce(read(ready))
      .mockReturnValueOnce(read({ __typename: 'RefTestNotFoundError' }));
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(blocked);
    lockEvents.complete();
    expectRetryOnWelcome();
    expect(store.error()).toBeNull();
    expect(startMutation).not.toHaveBeenCalled();
    expect(sessionLock).toHaveBeenCalledOnce();
    expect(navigate).toHaveBeenCalledOnce();
  });

  it('cancels the blocked credential recheck when a new session opens in the same tab', () => {
    const pending = new Subject<unknown>();
    const newLock = new Subject<unknown>();
    getRefTestByTokenFetch.mockReturnValueOnce(read(running)).mockReturnValueOnce(pending);
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(blocked);
    lockEvents.complete();
    expect(pending.observed).toBe(true);

    sessionLock.mockReturnValueOnce(newLock);
    facade.acquireSessionAndStart('rts1.replacement');
    expect(pending.observed).toBe(false);
    newLock.next(acquired);
    expect(store.questions()).toHaveLength(1);
    expect(store.startRefused()).toBe(false);
    expect(navigate).not.toHaveBeenCalled();
  });

  it('resumes with no saved answer after cutoff and applies extensions to the original timer', () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2029-01-01T10:00:00Z'));
    facade.acquireSessionAndStart(sessionToken);
    expect(store.questions()).toEqual([]);
    lockEvents.next(acquired);
    expect(store.timeRemainingSeconds()).toBe(20 * 60);
    expect(store.currentQuestionIndex()).toBe(0);
    expect(store.getSelectedAnswerIds()).toEqual([]);
    vi.advanceTimersByTime(60_000);
    extensionEvents.next({ data: { refTestTimeExtended: { newMaxTimeInMinutes: 40 } } });
    expect(store.timeRemainingSeconds()).toBe(29 * 60);
  });

  it.each(['online', 'focus'])('recovers missed extensions on %s and keeps unsaved answers', (event) => {
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(false);
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(acquired);
    store.selectAnswer('question-1', 'answer-1');
    getRefTestByTokenFetch.mockReturnValueOnce(of({ data: { refTestByToken: {
      ...running, serverTimeUtc: '2027-02-18T08:14:00Z', maxTimeInMinutes: 45,
    } } }));
    window.dispatchEvent(new Event(event));
    expect(store.timeRemainingSeconds()).toBe(30 * 60);
    expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
    expect(startMutation).toHaveBeenCalledOnce();
  });

  it('restores a completed review on reload without locking or starting the exam', () => {
    getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: {
      ...released,
      percentage: 80, scoringOutcome: 'POLICY_UNKNOWN', passingPercentage: null,
    } } }));
    facade.acquireSessionAndStart(sessionToken);
    expect(store.completed()).toBe(true);
    expect(store.result()).toMatchObject({ percentage: 80, scoringOutcome: 'POLICY_UNKNOWN', passingPercentage: null });
    expect(store.result()).not.toHaveProperty('questions');
    expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
    expect(store.startTime()).toBeNull();
    expect(sessionLock).not.toHaveBeenCalled();
    expect(startMutation).not.toHaveBeenCalled();
  });

  function startAndSelectAnswer() {
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(false);
    facade.acquireSessionAndStart(sessionToken);
    lockEvents.next(acquired);
    store.selectAnswer('question-1', 'answer-1');
  }

  const completed = {
    ...running, status: 'COMPLETED', availability: 'COMPLETED',
    scoreAvailability: 'RELEASED', reviewAvailability: 'PENDING',
    percentage: 80, scoringOutcome: 'FAILED', passingPercentage: 85, selectedAnswerIds: [],
  };

  const released = {
    ...completed, reviewAvailability: 'RELEASED', resultsSent: false, selectedAnswerIds: ['answer-1'],
    questions: [{ ...running.questions[0], answers: [{ ...running.questions[0].answers[0], isCorrect: true }] }],
  };
  const pending = { ...released, scoreAvailability: 'PENDING', reviewAvailability: 'PENDING', resultsSent: true };
  const read = (refTestByToken: unknown) => of({ data: { refTestByToken } });

  it('clears the exam on submission and retries a failed immediate review without a second submit or lease', () => {
    vi.useFakeTimers();
    startAndSelectAnswer();
    facade.triggerSave();
    completeMutation.mockReturnValue(of({ data: { completeRefTest: { participantRefTest: released } } }));
    getRefTestByTokenFetch.mockReturnValueOnce(throwError(() => new Error('offline'))).mockReturnValue(read(released));
    facade.submit();
    vi.advanceTimersByTime(600);
    expect(store.refreshFailed()).toBe(true);
    expect(store.result()?.percentage).toBe(80);
    expect(store.questions()).toEqual([]);
    expect(store.getSelectedAnswerIds()).toEqual([]);
    expect(saveProgressMutation).not.toHaveBeenCalled();
    expect(store.startTime()).toBeNull();
    facade.refreshResults();
    expect(store.refreshFailed()).toBe(false);
    expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
    vi.advanceTimersByTime(900_000);
    expect(getRefTestByTokenFetch).toHaveBeenCalledTimes(3);
    expect(sessionLock).toHaveBeenCalledOnce();
    expect(completeMutation).toHaveBeenCalledOnce();
  });

  it('polls only when visible, backs off, then permits a later explicit refresh without a login', () => {
    vi.useFakeTimers();
    const hidden = vi.spyOn(document, 'hidden', 'get').mockReturnValue(true);
    getRefTestByTokenFetch.mockReturnValue(read(pending));
    facade.acquireSessionAndStart(sessionToken);
    expect(store.result()?.percentage).toBeUndefined();
    expect(store.questions()).toEqual([]);
    vi.advanceTimersByTime(15_000);
    expect(getRefTestByTokenFetch).toHaveBeenCalledOnce();
    hidden.mockReturnValue(false);
    document.dispatchEvent(new Event('visibilitychange'));
    vi.advanceTimersByTime(29_999);
    expect(getRefTestByTokenFetch).toHaveBeenCalledTimes(2);
    vi.advanceTimersByTime(1);
    expect(getRefTestByTokenFetch).toHaveBeenCalledTimes(3);
    vi.advanceTimersByTime(3_600_000);
    expect(getRefTestByTokenFetch).toHaveBeenCalledTimes(7);
    getRefTestByTokenFetch.mockReturnValue(read(completed));
    window.dispatchEvent(new Event('online'));
    expect(store.result()?.percentage).toBe(80);
    expect(store.questions()).toEqual([]);
    getRefTestByTokenFetch.mockReturnValue(read(released));
    facade.refreshResults();
    expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
    expect(sessionLock).not.toHaveBeenCalled();
    expect(startMutation).not.toHaveBeenCalled();
  });

  it('discards late and partial responses, including on an identity change', () => {
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(false);
    const late = new Subject<unknown>();
    getRefTestByTokenFetch.mockReturnValueOnce(read(pending)).mockReturnValueOnce(late)
      .mockReturnValueOnce(read({ ...released, numberOfQuestions: 2 })).mockReturnValueOnce(read(released))
      .mockReturnValueOnce(late).mockReturnValueOnce(read({ ...pending, id: 'second' }));
    facade.acquireSessionAndStart(sessionToken);
    facade.refreshResults();
    facade.refreshResults();
    expect(late.observed).toBe(false);
    expect(store.refreshFailed()).toBe(true);
    expect(store.questions()).toEqual([]);
    window.dispatchEvent(new Event('focus'));
    expect(store.questions()).toHaveLength(1);
    facade.refreshResults();
    expect(late.observed).toBe(true);
    facade.acquireSessionAndStart('rts1.other');
    expect(late.observed).toBe(false);
    expect(store.questions()).toEqual([]);
    expect(store.result()?.percentage).toBeUndefined();
    expect(store.token()).toBe('rts1.other');
  });

  it.each(['expired', 'denied', 'rotated', 'withdrawn'])('forgets released material on %s access', reason => {
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(false);
    getRefTestByTokenFetch.mockReturnValueOnce(read(released)).mockReturnValueOnce(
      reason === 'denied' ? throwError(() => ({ statusCode: 403 })) :
        read({ __typename: reason === 'expired' ? 'RefTestExpiredError' : 'RefTestNotFoundError' }));
    facade.acquireSessionAndStart(sessionToken);
    if (reason === 'withdrawn') facade.withdrawConsent();
    else facade.refreshResults();
    expect(store.questions()).toEqual([]);
    expect(store.result()).toBeNull();
    expect(store.token()).toBe('');
    expect(store.startRefused() || store.withdrawalQueued()).toBe(true);
    window.dispatchEvent(new Event('online'));
    expect(getRefTestByTokenFetch).toHaveBeenCalledTimes(reason === 'withdrawn' ? 1 : 2);
  });

  it('hides the old questions when the lock ends because staff reset the attempt', () => {
    startAndSelectAnswer();
    getRefTestByTokenFetch.mockReturnValueOnce(of({ data: { refTestByToken: ready } }));
    lockEvents.complete();
    expect(getRefTestByTokenFetch).toHaveBeenCalledTimes(2);
    expectRetryOnWelcome();
    expect(extensionEvents.observed).toBe(false);
    expect(startMutation).toHaveBeenCalledOnce();
  });

  it('rechecks a revoked credential immediately when the server closes the lock', () => {
    startAndSelectAnswer();
    getRefTestByTokenFetch.mockReturnValueOnce(of({
      data: { refTestByToken: { __typename: 'RefTestNotFoundError' } },
    }));
    lockEvents.complete();
    expectRetryOnWelcome();
    expect(sessionLock).toHaveBeenCalledOnce();
  });

  it('discards the previous identity on definitive access denial after a hidden tab loses its lease', () => {
    startAndSelectAnswer();
    vi.spyOn(document, 'hidden', 'get').mockReturnValue(true);
    getRefTestByTokenFetch.mockReturnValueOnce(throwError(() => ({ status: 403 })));
    lockEvents.complete();
    expectRetryOnWelcome();
    expect(store.getSelectedAnswerIds()).toEqual([]);
    expect(extensionEvents.observed).toBe(false);
    expect(sessionLock).toHaveBeenCalledOnce();
    expect(completeMutation).not.toHaveBeenCalled();
  });

  it('reacquires a lost lease for the same running attempt without starting again', () => {
    startAndSelectAnswer();
    const newLock = new Subject<unknown>();
    sessionLock.mockReturnValueOnce(newLock);
    lockEvents.complete();
    expect(store.loading()).toBe(true);
    expect(sessionLock).toHaveBeenCalledTimes(2);
    newLock.next(acquired);
    expect(store.loading()).toBe(false);
    expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
    expect(startMutation).toHaveBeenCalledOnce();
    expect(navigate).not.toHaveBeenCalled();

    getRefTestByTokenFetch.mockReturnValueOnce(of({ data: { refTestByToken: completed } }));
    newLock.complete();
    expect(store.completed()).toBe(true);
    expect(store.loading()).toBe(false);
    expect(sessionLock).toHaveBeenCalledTimes(2);
  });

  it('preserves local answers when a previously recovered lease is lost again', () => {
    startAndSelectAnswer();
    const firstRecovery = new Subject<unknown>();
    const secondRecovery = new Subject<unknown>();
    sessionLock.mockReturnValueOnce(firstRecovery).mockReturnValueOnce(secondRecovery);
    lockEvents.complete();
    firstRecovery.next(acquired);
    firstRecovery.complete();
    secondRecovery.next(acquired);
    expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
    expect(store.loading()).toBe(false);
    expect(store.error()).toBeNull();
    expect(sessionLock).toHaveBeenCalledTimes(3);
    expect(startMutation).toHaveBeenCalledOnce();
  });

  it('does not recheck or redirect on a late lock completion during submission', () => {
    startAndSelectAnswer();
    const response = new Subject<unknown>();
    completeMutation.mockReturnValue(response);
    facade.submit();
    lockEvents.complete();
    response.next({ data: { completeRefTest: { participantRefTest: completed } } });
    response.complete();
    expect(store.completed()).toBe(true);
    expect(store.result()).toMatchObject({ percentage: 80, scoringOutcome: 'FAILED', passingPercentage: 85 });
    expect(store.result()).not.toHaveProperty('questions');
    expect(getRefTestByTokenFetch).toHaveBeenCalledOnce();
    expect(navigate).not.toHaveBeenCalled();
  });

  it('restores server auto-completion on focus after the tab was suspended', () => {
    startAndSelectAnswer();
    getRefTestByTokenFetch.mockReturnValueOnce(of({ data: { refTestByToken: completed } }));
    window.dispatchEvent(new Event('focus'));
    expect(store.completed()).toBe(true);
    expect(store.result()).toMatchObject({ percentage: 80, scoringOutcome: 'FAILED', passingPercentage: 85 });
    expect(store.getSelectedAnswerIds()).toEqual([]);
    expect(store.startTime()).toBeNull();
    expect(store.timeRemainingSeconds()).toBe(0);
    expect(lockEvents.observed).toBe(false);
    expect(extensionEvents.observed).toBe(false);
    expect(completeMutation).not.toHaveBeenCalled();
    expect(getRefTestByTokenFetch).toHaveBeenCalledTimes(2);
    expect(navigate).not.toHaveBeenCalled();
  });

  it.each([
    ['online', 'RefTestExpiredError'],
    ['focus', 'RefTestNotFoundError'],
    ['online', 'InvalidRefTestStatusError'],
  ])('stops a stale attempt on %s after %s', (event, __typename) => {
    startAndSelectAnswer();
    getRefTestByTokenFetch.mockReturnValueOnce(of({ data: { refTestByToken: { __typename } } }));
    window.dispatchEvent(new Event(event));
    expectRetryOnWelcome();
    expect(lockEvents.observed).toBe(false);
    expect(extensionEvents.observed).toBe(false);
    expect(store.getSelectedAnswerIds()).toEqual([]);
    expect(store.timeRemainingSeconds()).toBe(0);
    expect(completeMutation).not.toHaveBeenCalled();
  });

  it('submits the local answers once during the server grace period after reconnect', () => {
    startAndSelectAnswer();
    const submission = new Subject<unknown>();
    completeMutation.mockReturnValue(submission);
    getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: {
      ...running, availability: 'CLOSED', serverTimeUtc: '2027-02-18T08:29:30Z', questions: [],
    } } }));
    window.dispatchEvent(new Event('online'));
    window.dispatchEvent(new Event('focus'));
    expect(completeMutation).toHaveBeenCalledOnce();
    expect(completeMutation.mock.calls[0][0].variables.input.selectedAnswerIds).toEqual(['answer-1']);
    expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
    expect(store.timeRemainingSeconds()).toBe(0);
    expect(store.beginAutoSubmit()).toBe(false);
    submission.next({ data: { completeRefTest: { participantRefTest: completed } } });
    expect(store.completed()).toBe(true);
    expect(navigate).not.toHaveBeenCalled();
  });

  it('retains the active attempt on transient errors and revalidates on the next focus', () => {
    startAndSelectAnswer();
    getRefTestByTokenFetch
      .mockReturnValueOnce(throwError(() => new Error('unavailable')))
      .mockReturnValueOnce(of({ data: { refTestByToken: completed } }));
    window.dispatchEvent(new Event('online'));
    expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
    expect(store.startTime()?.getTime()).toBe(Date.parse(running.startedAt));
    expect(lockEvents.observed).toBe(true);
    expect(navigate).not.toHaveBeenCalled();
    window.dispatchEvent(new Event('focus'));
    expect(store.completed()).toBe(true);
  });

  it.each(['timer', 'submission'])('ignores a late %s reconciliation after queued withdrawal', (source) => {
    startAndSelectAnswer();
    const response = new Subject<unknown>();
    getRefTestByTokenFetch.mockReturnValue(response);
    if (source === 'timer') window.dispatchEvent(new Event('online'));
    else facade.submit();
    expect(response.observed).toBe(true);
    facade.withdrawConsent();
    expect(response.observed).toBe(false);
    response.next({ data: { refTestByToken: completed } });
    expect(store.withdrawalQueued()).toBe(true);
    expect(store.completed()).toBe(false);
    expect(store.result()).toBeNull();
    expect(navigate).not.toHaveBeenCalled();
  });

  it.each(['expired', 'forbidden'])('does not resubmit when reconciliation proves access is %s', reason => {
    startAndSelectAnswer();
    completeMutation.mockReturnValue(throwError(() => new Error('lost')));
    getRefTestByTokenFetch.mockReturnValue(reason === 'expired' ?
      read({ __typename: 'RefTestExpiredError' }) : throwError(() => ({ status: 403 })));
    facade.submit();
    expectRetryOnWelcome();
    expect(store.getSelectedAnswerIds()).toEqual([]);
    facade.submit();
    expect(completeMutation).toHaveBeenCalledOnce();
  });

  it('clears a previously released review on a definitive withdrawal denial', () => {
    getRefTestByTokenFetch.mockReturnValue(read(released));
    facade.acquireSessionAndStart(sessionToken);
    withdrawalMutation.mockReturnValue(of({ data: { withdrawConsent: {
      boolean: false, errors: [{ __typename: 'RefTestNotFoundError' }],
    } } }));
    facade.withdrawConsent();
    expectRetryOnWelcome();
    expect(store.result()).toBeNull();
  });

  it('keeps an in-flight consent request active across completion for the same participant', () => {
    startAndSelectAnswer();
    const response = new Subject<unknown>();
    withdrawalMutation.mockReturnValue(response);
    facade.withdrawConsent();
    getRefTestByTokenFetch.mockReturnValue(read(released));
    window.dispatchEvent(new Event('online'));
    expect(store.completed()).toBe(true);
    response.next({ data: { withdrawConsent: { boolean: true, errors: [] } } });
    expect(store.withdrawalQueued()).toBe(true);
    expect(store.questions()).toEqual([]);
    expect(store.result()).toBeNull();
  });

  it('shows the queued state only after the API accepts the durable request', () => {
    store.token.set(sessionToken);
    store.showWithdrawDialog.set(true);

    facade.withdrawConsent();

    expect(withdrawalMutation).toHaveBeenCalledWith({
      variables: { input: { token: sessionToken } },
      fetchPolicy: 'no-cache',
    });
    expect(store.withdrawalQueued()).toBe(true);
    expect(store.showWithdrawDialog()).toBe(false);
  });

  it('keeps the request in the confirmation state when the API does not accept it', () => {
    withdrawalMutation.mockReturnValue(
      of({
        data: {
          withdrawConsent: {
            boolean: false,
            errors: [],
          },
        },
      }),
    );
    store.token.set(sessionToken);
    store.showWithdrawDialog.set(true);

    facade.withdrawConsent();

    expect(store.withdrawError()).toBe(true);
    expect(store.withdrawalQueued()).toBe(false);
    expect(store.showWithdrawDialog()).toBe(true);
  });

  it('retries a failed submission with its original answer snapshot and prevents duplicates', () => {
    const firstResponse = new Subject<unknown>();
    completeMutation.mockReturnValue(firstResponse);
    store.token.set(sessionToken);
    store.currentLanguage.set('fr');
    store.initQuestions([
      {
        id: 'question-1',
        phrase: { en: 'Question' },
        answers: [{ id: 'answer-1', phrase: { en: 'Answer' } }],
      },
    ]);
    store.selectAnswer('question-1', 'answer-1');

    facade.submit();
    const originalInput = completeMutation.mock.calls[0][0].variables.input;
    facade.submit();

    expect(completeMutation).toHaveBeenCalledOnce();

    firstResponse.next({
      data: { completeRefTest: { participantRefTest: null } },
    });
    firstResponse.complete();

    expect(store.error()).toBe('submit_failed');
    expect(store.selectedAnswers()['question-1']).toEqual(new Set(['answer-1']));

    completeMutation.mockReturnValue(
      of({ data: { completeRefTest: { participantRefTest: null } } }),
    );
    facade.submit();

    expect(completeMutation).toHaveBeenCalledTimes(2);
    expect(completeMutation.mock.calls[1][0].variables.input).toBe(originalInput);
    expect(originalInput).toEqual({
      token: sessionToken,
      selectedAnswerIds: ['answer-1'],
      language: 'fr',
    });
  });

  it('closes the confirm dialog on submit but shows results only after the server accepts', () => {
    const response = new Subject<unknown>();
    completeMutation.mockReturnValue(response);
    store.token.set(sessionToken);
    store.showSubmitDialog.set(true);

    facade.submit();

    expect(store.showSubmitDialog()).toBe(false);
    expect(store.loading()).toBe(true);
    expect(store.completed()).toBe(false);

    response.next({ data: { completeRefTest: { participantRefTest: null } } });
    response.complete();

    expect(store.completed()).toBe(false);
    expect(store.error()).toBe('submit_failed');
  });

  it('restores a committed submission after its response is lost', () => {
    const firstResponse = new Subject<unknown>();
    completeMutation.mockReturnValue(firstResponse);
    getRefTestByTokenFetch.mockReturnValue(
      of({
        data: {
          refTestByToken: {
            __typename: 'ParticipantRefTest',
            status: 'COMPLETED',
            availability: 'COMPLETED',
            scoreAvailability: 'RELEASED',
            reviewAvailability: 'RELEASED',
            numberOfQuestions: 1,
            questions: [
              {
                id: 'question-1',
                number: '1',
                phrase: { en: 'Question' },
                answers: [
                  {
                    id: 'answer-1',
                    number: '1',
                    phrase: { en: 'Answer' },
                    isCorrect: true,
                  },
                ],
              },
            ],
            selectedAnswerIds: ['answer-1'],
            questionScore: 1,
            questionTotal: 1,
            answerScore: 1,
            answerTotal: 1,
            percentage: 100,
            scoringOutcome: 'PASSED',
            passingPercentage: 100,
            sendResultsAutomatically: false,
            resultsSent: false,
          },
        },
      }),
    );
    store.token.set(sessionToken);
    store.initQuestions([
      {
        id: 'question-1',
        phrase: { en: 'Question' },
        answers: [{ id: 'answer-1', phrase: { en: 'Answer' } }],
      },
    ]);
    store.selectAnswer('question-1', 'answer-1');

    facade.submit();
    firstResponse.error(new Error('connection lost after server commit'));

    expect(getRefTestByTokenFetch).toHaveBeenCalledWith({
      variables: { token: sessionToken },
      fetchPolicy: 'no-cache',
      context: { queryDeduplication: false },
    });
    expect(store.completed()).toBe(true);
    expect(store.result()).toMatchObject({
      questionScore: 1,
      questionTotal: 1,
      answerScore: 1,
      answerTotal: 1,
      percentage: 100,
      scoringOutcome: 'PASSED',
      passingPercentage: 100,
    });
    expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
    expect(store.error()).toBeNull();

    facade.submit();
    expect(completeMutation).toHaveBeenCalledOnce();
  });

  it('keeps the submission snapshot available when reconciliation fails', () => {
    const firstResponse = new Subject<unknown>();
    completeMutation.mockReturnValue(firstResponse);
    getRefTestByTokenFetch.mockReturnValue(throwError(() => new Error('query failed')));
    store.token.set(sessionToken);
    store.currentLanguage.set('nl');
    store.initQuestions([
      {
        id: 'question-1',
        phrase: { en: 'Question' },
        answers: [{ id: 'answer-1', phrase: { en: 'Answer' } }],
      },
    ]);
    store.selectAnswer('question-1', 'answer-1');

    facade.submit();
    const originalInput = completeMutation.mock.calls[0][0].variables.input;
    firstResponse.error(new Error('submission response lost'));

    expect(store.error()).toBe('submit_failed');
    expect(store.completed()).toBe(false);
    expect(store.loading()).toBe(false);

    getRefTestByTokenFetch.mockReturnValue(
      of({
        data: {
          refTestByToken: {
            __typename: 'ParticipantRefTest',
            status: 'IN_PROGRESS',
          },
        },
      }),
    );
    completeMutation.mockReturnValue(
      of({ data: { completeRefTest: { participantRefTest: null } } }),
    );
    facade.submit();

    expect(completeMutation).toHaveBeenCalledTimes(2);
    expect(completeMutation.mock.calls[1][0].variables.input).toBe(originalInput);
  });

  it('flushes a pending progress save immediately and cancels its debounce', async () => {
    const saveResponse = new Subject<unknown>();
    saveProgressMutation.mockReturnValue(saveResponse);
    store.token.set(sessionToken);
    store.initQuestions([
      {
        id: 'question-1',
        phrase: { en: 'Question' },
        answers: [{ id: 'answer-1', phrase: { en: 'Answer' } }],
      },
    ]);
    store.selectAnswer('question-1', 'answer-1');

    vi.useFakeTimers();
    try {
      facade.triggerSave();
      expect(saveProgressMutation).not.toHaveBeenCalled();

      let saved: boolean | undefined;
      facade.flushPendingSave().subscribe((result) => (saved = result));
      expect(saveProgressMutation).toHaveBeenCalledOnce();
      expect(saveProgressMutation.mock.calls[0][0].variables.input).toMatchObject({
        token: sessionToken,
        currentQuestionIndex: 0,
        selectedAnswerIds: ['answer-1'],
      });

      saveResponse.next({
        data: {
          saveRefTestProgress: {
            participantRefTest: {
              id: 'ref-test',
              currentQuestionIndex: 0,
              selectedAnswerIds: ['answer-1'],
            },
          },
        },
      });
      saveResponse.complete();

      expect(saved).toBe(true);
      await vi.advanceTimersByTimeAsync(500);
      expect(saveProgressMutation).toHaveBeenCalledOnce();
    } finally {
      vi.useRealTimers();
    }
  });

  it('does not approve a pending progress save the API did not accept', () => {
    saveProgressMutation.mockReturnValue(
      of({ data: { saveRefTestProgress: { participantRefTest: null } } }),
    );
    store.token.set(sessionToken);

    let saved: boolean | undefined;
    facade.flushPendingSave().subscribe((result) => (saved = result));
    expect(saved).toBe(false);
  });
});
