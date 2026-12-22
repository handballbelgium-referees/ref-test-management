import { TestBed } from '@angular/core/testing';
import { TranslateService } from '@ngx-translate/core';
import { of, Subject, throwError } from 'rxjs';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import {
  CompleteRefTestGQL,
  GetRefTestByTokenGQL,
  RefTestSessionLockGQL,
  RefTestTimeExtendedGQL,
  SaveRefTestProgressGQL,
  StartRefTestGQL,
  WithdrawConsentGQL,
} from '../../../../../graphql/generated';
import { RefTestFacade } from './ref-test.facade';
import { RefTestStore } from './ref-test.store';

describe('RefTestFacade', () => {
  const sessionToken = 'rts1.session-token';
  let facade: RefTestFacade;
  let store: RefTestStore;
  let startMutation: ReturnType<typeof vi.fn>;
  let withdrawalMutation: ReturnType<typeof vi.fn>;
  let completeMutation: ReturnType<typeof vi.fn>;
  let saveProgressMutation: ReturnType<typeof vi.fn>;
  let getRefTestByTokenFetch: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    startMutation = vi.fn();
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
              progressRevision: 'ack',
              progressLanguage: 'en',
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
    getRefTestByTokenFetch = vi.fn().mockReturnValue(
      of({
        data: {
          refTestByToken: {
            __typename: 'ParticipantRefTest',
            status: 'IN_PROGRESS',
          },
        },
      }),
    );

    TestBed.configureTestingModule({
      providers: [
        RefTestStore,
        RefTestFacade,
        { provide: TranslateService, useValue: { currentLang: () => 'en' } },
        { provide: StartRefTestGQL, useValue: { mutate: startMutation } },
        { provide: CompleteRefTestGQL, useValue: { mutate: completeMutation } },
        { provide: GetRefTestByTokenGQL, useValue: { fetch: getRefTestByTokenFetch } },
        { provide: SaveRefTestProgressGQL, useValue: { mutate: saveProgressMutation } },
        { provide: RefTestTimeExtendedGQL, useValue: { subscribe: () => of() } },
        { provide: RefTestSessionLockGQL, useValue: {} },
        { provide: WithdrawConsentGQL, useValue: { mutate: withdrawalMutation } },
      ],
    });

    facade = TestBed.inject(RefTestFacade);
    store = TestBed.inject(RefTestStore);
  });

  it.each([['q1'], ['q1', 'q1'], []])('blocks an incomplete or duplicate start response %s', (...ids) => {
    startMutation.mockReturnValue(of({ data: { startRefTest: {
      participantRefTest: {
        numberOfQuestions: 2,
        questions: ids.map((id) => ({ id, answers: [{ id: 'a' }] })),
      },
    } } }));
    facade.start(sessionToken);
    expect(store.error()).toBe('rules_questions_unavailable_error');
    expect(store.questions()).toEqual([]);
    expect(store.startTime()).toBeNull();
    expect(store.loading()).toBe(false);
  });

  it('shows the queued state only after the API accepts the durable request', () => {
    store.token.set(sessionToken);
    store.showWithdrawDialog.set(true);

    facade.withdrawConsent();

    expect(withdrawalMutation).toHaveBeenCalledWith({
      variables: { input: { token: sessionToken } },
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

  it('reconciles an accepted submission by bounded reads without submitting twice', async () => {
    vi.useFakeTimers();
    try {
      const pending = { __typename: 'ParticipantRefTest', status: 'IN_PROGRESS', submissionPending: true };
      getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: pending } }));
      store.token.set(sessionToken);
      facade.submit();
      expect(store.readOnly()).toBe(true);
      expect(store.completed()).toBe(false);
      expect(store.error()).toBeNull();
      facade.submit();
      await vi.advanceTimersByTimeAsync(60000);
      expect(completeMutation).toHaveBeenCalledOnce();
      expect(getRefTestByTokenFetch).toHaveBeenCalledTimes(6);
      expect(store.submissionState()).toBe('pending');
      getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: {
        ...pending, submissionPending: false, status: 'COMPLETED', selectedAnswerIds: [], questions: [],
      } } }));
      facade.checkSubmission();
      expect(store.completed()).toBe(true);
      expect(store.submissionState()).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('locks a failed reservation on reload without starting or scoring', () => {
    getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: {
      __typename: 'ParticipantRefTest', status: 'IN_PROGRESS', submissionFailed: true,
    } } }));
    facade.acquireSessionAndStart(sessionToken);
    expect(store.submissionState()).toBe('failed');
    expect(store.readOnly()).toBe(true);
    expect(startMutation).not.toHaveBeenCalled();
    expect(completeMutation).not.toHaveBeenCalled();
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
    });
    expect(store.completed()).toBe(true);
    expect(store.result()).toMatchObject({
      questionScore: 1,
      questionTotal: 1,
      answerScore: 1,
      answerTotal: 1,
      percentage: 100,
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

  const attempt = {
    __typename: 'ParticipantRefTest', id: 'test', status: 'IN_PROGRESS', numberOfQuestions: 1,
    startedAt: '2026-01-01T10:00:00Z', serverUtc: '2026-01-01T10:29:59.800Z',
    deadlineUtc: '2026-01-01T10:30:00Z', maxTimeInMinutes: 30, progressRevision: 'initial',
    progressLanguage: 'en', currentQuestionIndex: 0, selectedAnswerIds: [],
    questions: [{ id: 'q', phrase: { en: 'Question' }, answers: [{ id: 'answer-1', phrase: { en: 'Answer' } }] }],
  };

  function editBeforeZero() {
    startMutation.mockReturnValue(of({ data: { startRefTest: { participantRefTest: attempt } } }));
    facade.start(sessionToken);
    store.selectAnswer('q', 'answer-1');
    facade.triggerSave();
    vi.advanceTimersByTime(250);
    getRefTestByTokenFetch.mockReturnValueOnce(throwError(() => new Error('offline')));
    facade.tick();
    vi.advanceTimersByTime(500);
  }

  it('checks time when the debounce ends before the next timer tick', () => {
    vi.useFakeTimers();
    try {
      startMutation.mockReturnValue(of({ data: { startRefTest: { participantRefTest: attempt } } }));
      facade.start(sessionToken);
      store.selectAnswer('q', 'answer-1');
      facade.triggerSave();
      vi.advanceTimersByTime(501);
      expect(saveProgressMutation).not.toHaveBeenCalled();
      expect(store.saveStatus()).toBe('unsaved');
      expect(store.readOnly()).toBe(true);
    } finally { vi.useRealTimers(); }
  });

  it('reconciles an edit interrupted by zero only after a confirmed extension', () => {
    vi.useFakeTimers();
    try {
      editBeforeZero();
      expect(store.timingUncertain()).toBe(true);
      expect(store.saveStatus()).toBe('unsaved');
      const refresh = new Subject<unknown>();
      getRefTestByTokenFetch.mockReturnValueOnce(refresh);
      window.dispatchEvent(new Event('online'));
      expect(saveProgressMutation).not.toHaveBeenCalled();
      refresh.next({ data: { refTestByToken: {
        ...attempt, deadlineUtc: '2026-01-01T10:45:00Z', maxTimeInMinutes: 45, progressRevision: 'extended',
      } } });
      expect(saveProgressMutation).toHaveBeenCalledOnce();
      expect(saveProgressMutation.mock.calls[0][0].variables.input).toMatchObject({
        selectedAnswerIds: ['answer-1'], expectedRevision: 'extended', language: 'en', currentQuestionIndex: 0,
      });
      expect(store.saveStatus()).toBe('saved');
      vi.advanceTimersByTime(5000);
      expect(saveProgressMutation).toHaveBeenCalledOnce();
      expect(completeMutation).not.toHaveBeenCalled();
    } finally { vi.useRealTimers(); }
  });

  it('submits the last edit exactly once when the server confirms zero', () => {
    vi.useFakeTimers();
    try {
      editBeforeZero();
      completeMutation.mockReturnValue(of({ data: { completeRefTest: { participantRefTest: {} } } }));
      getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: {
        ...attempt, serverUtc: attempt.deadlineUtc,
      } } }));
      window.dispatchEvent(new Event('online'));
      window.dispatchEvent(new Event('online'));
      facade.tick();
      expect(completeMutation).toHaveBeenCalledOnce();
      expect(completeMutation.mock.calls[0][0].variables.input.selectedAnswerIds).toEqual(['answer-1']);
      expect(saveProgressMutation).not.toHaveBeenCalled();
    } finally { vi.useRealTimers(); }
  });

  it('shows when authoritative completion omitted the local answer and never saves it late', () => {
    vi.useFakeTimers();
    try {
      editBeforeZero();
      getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: {
        ...attempt, status: 'COMPLETED', selectedAnswerIds: [],
      } } }));
      window.dispatchEvent(new Event('online'));
      vi.advanceTimersByTime(9000);
      expect(store.completed()).toBe(true);
      expect(store.getSelectedAnswerIds()).toEqual([]);
      expect(store.unsubmittedChanges()).toBe(true);
      expect(completeMutation).not.toHaveBeenCalled();
      expect(saveProgressMutation).not.toHaveBeenCalled();
    } finally { vi.useRealTimers(); }
  });

  it('reconciles an in-flight save committed at zero without duplicating it on reconnect', () => {
    vi.useFakeTimers();
    try {
      const ack = new Subject<unknown>();
      saveProgressMutation.mockReturnValueOnce(ack);
      startMutation.mockReturnValue(of({ data: { startRefTest: { participantRefTest: attempt } } }));
      facade.start(sessionToken);
      store.selectAnswer('q', 'answer-1');
      facade.save();
      vi.advanceTimersByTime(250);
      getRefTestByTokenFetch.mockReturnValueOnce(throwError(() => new Error('offline')));
      facade.tick();
      expect(store.saveStatus()).toBe('unsaved');
      const saved = { ...attempt, selectedAnswerIds: ['answer-1'], progressRevision: 'ack' };
      ack.next({ data: { saveRefTestProgress: { participantRefTest: saved } } });
      expect(store.saveStatus()).toBe('unsaved');
      getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: {
        ...saved, deadlineUtc: '2026-01-01T10:45:00Z', maxTimeInMinutes: 45,
      } } }));
      window.dispatchEvent(new Event('online'));
      window.dispatchEvent(new Event('online'));
      expect(store.saveStatus()).toBe('saved');
      expect(saveProgressMutation).toHaveBeenCalledOnce();
    } finally { vi.useRealTimers(); }
  });

  it('does not rebase a local edit over progress from a different session', () => {
    vi.useFakeTimers();
    try {
      editBeforeZero();
      getRefTestByTokenFetch.mockReturnValue(of({ data: { refTestByToken: {
        ...attempt, progressLanguage: 'fr', deadlineUtc: '2026-01-01T10:45:00Z', maxTimeInMinutes: 45,
      } } }));
      window.dispatchEvent(new Event('online'));
      expect(store.saveStatus()).toBe('unsaved');
      expect(store.getSelectedAnswerIds()).toEqual(['answer-1']);
      expect(saveProgressMutation).not.toHaveBeenCalled();
    } finally { vi.useRealTimers(); }
  });

  it('ignores an older timing response and rechecks zero before submitting once', () => {
    const start = new Date('2026-01-01T10:00:00Z');
    store.token.set(sessionToken);
    store.setTimer(start, 30);
    const old = new Subject<unknown>();
    const sample = (minutes: number) => ({ data: { refTestByToken: {
      __typename: 'ParticipantRefTest', status: 'IN_PROGRESS', maxTimeInMinutes: minutes,
      serverUtc: '2026-01-01T10:30:00Z', deadlineUtc: new Date(+start + minutes * 60000).toISOString(),
    } } });
    getRefTestByTokenFetch.mockReturnValueOnce(old).mockReturnValueOnce(of(sample(45)));
    facade.syncTiming();
    facade.syncTiming();
    old.next(sample(30));
    expect(store.timeRemainingSeconds()).toBe(900);
    expect(completeMutation).not.toHaveBeenCalled();
    getRefTestByTokenFetch.mockReturnValueOnce(of(sample(30)));
    facade.syncTiming();
    facade.tick();
    expect(completeMutation).toHaveBeenCalledOnce();
  });

  it('never clears a newer change with an old acknowledgment and stops on completion', () => {
    vi.useFakeTimers();
    try {
      store.token.set(sessionToken);
      const old = new Subject<unknown>();
      saveProgressMutation.mockReturnValueOnce(old).mockReturnValueOnce(throwError(() => new Error('offline')));
      facade.save();
      store.currentQuestionIndex.set(1);
      facade.triggerSave();
      vi.advanceTimersByTime(501);
      expect(saveProgressMutation).toHaveBeenCalledOnce();
      old.next({ data: { saveRefTestProgress: { participantRefTest: {
        progressRevision: 'first', selectedAnswerIds: [], currentQuestionIndex: 0, progressLanguage: 'en',
      } } } });
      expect(saveProgressMutation.mock.calls[1][0].variables.input.expectedRevision).toBe('first');
      expect(store.saveStatus()).toBe('unsaved');
      store.complete({});
      vi.advanceTimersByTime(15000);
      expect(saveProgressMutation).toHaveBeenCalledTimes(2);
    } finally { vi.useRealTimers(); }
  });

  it('recognizes a lost save acknowledgment on reconnect without writing again', () => {
    store.token.set(sessionToken);
    saveProgressMutation.mockReturnValueOnce(throwError(() => new Error('lost')));
    facade.save();
    expect(store.saveStatus()).toBe('unsaved');
    getRefTestByTokenFetch.mockReturnValueOnce(of({ data: { refTestByToken: {
      __typename: 'ParticipantRefTest', status: 'IN_PROGRESS', progressRevision: 'committed',
      currentQuestionIndex: 0, selectedAnswerIds: [], progressLanguage: 'en',
    } } }));
    window.dispatchEvent(new Event('online'));
    expect(store.saveStatus()).toBe('saved');
    expect(saveProgressMutation).toHaveBeenCalledOnce();
  });

  it('keeps unsaved visible until the latest snapshot persists after a lost response', () => {
    vi.useFakeTimers();
    try {
      store.token.set(sessionToken);
      saveProgressMutation.mockReturnValueOnce(throwError(() => new Error('lost')));
      facade.save();
      store.currentQuestionIndex.set(2);
      facade.triggerSave();
      expect(store.saveStatus()).toBe('unsaved');
      getRefTestByTokenFetch.mockReturnValueOnce(of({ data: { refTestByToken: {
        __typename: 'ParticipantRefTest', status: 'IN_PROGRESS', progressRevision: 'old',
        currentQuestionIndex: 0, selectedAnswerIds: [], progressLanguage: 'en',
      } } }));
      const response = new Subject<unknown>();
      saveProgressMutation.mockReturnValueOnce(response);
      vi.advanceTimersByTime(501);
      expect(saveProgressMutation.mock.calls[1][0].variables.input).toMatchObject({
        expectedRevision: 'old', currentQuestionIndex: 2,
      });
      expect(store.saveStatus()).toBe('unsaved');
      response.next({ data: { saveRefTestProgress: { participantRefTest: {
        progressRevision: 'new', currentQuestionIndex: 2, selectedAnswerIds: [], progressLanguage: 'en',
      } } } });
      expect(store.saveStatus()).toBe('saved');
    } finally { vi.useRealTimers(); }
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
              progressRevision: 'ack',
              progressLanguage: 'en',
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
