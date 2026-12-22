import { DestroyRef, Service, inject } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import {
  EMPTY,
  Observable,
  Subject,
  catchError,
  concatMap,
  switchMap,
  debounce,
  defaultIfEmpty,
  distinctUntilChanged,
  filter,
  finalize,
  map,
  of,
  take,
  tap,
  timer,
  timeout,
  fromEvent,
  merge,
} from 'rxjs';
import {
  CompleteRefTestGQL,
  CompleteRefTestMutation,
  GetRefTestByTokenGQL,
  GetRefTestByTokenQuery,
  RefTestSessionLockGQL,
  RefTestTimeExtendedGQL,
  SaveRefTestProgressGQL,
  StartRefTestGQL,
  StartRefTestMutation,
  WithdrawConsentGQL,
  WithdrawConsentMutation,
} from '../../../../../graphql/generated';
import { runMutation } from '../../../shared/utils/apollo-utils';
import { toSnakeCase } from '../../../shared/utils/string-utils';
import { Question as QuestionModel } from './ref-test.models';
import { RefTestStore } from './ref-test.store';

type StartRefTestPayload = StartRefTestMutation['startRefTest'];
type CompleteRefTestPayload = CompleteRefTestMutation['completeRefTest']['participantRefTest'];
type ParticipantRefTestByToken = Extract<
  GetRefTestByTokenQuery['refTestByToken'],
  { __typename: 'ParticipantRefTest' }
>;
type WithdrawConsentPayload = WithdrawConsentMutation['withdrawConsent'];

type SaveProgressRequest = {
  immediate: boolean;
  revision: number;
  token: string;
  input: { currentQuestionIndex: number; selectedAnswerIds: string[]; language: string };
  result?: Subject<boolean>;
};

@Service({ autoProvided: false })
export class RefTestFacade {
  private readonly _destroyRef = inject(DestroyRef);
  private readonly _store = inject(RefTestStore);

  private readonly _startRefTestGQL = inject(StartRefTestGQL);
  private readonly _completeRefTestGQL = inject(CompleteRefTestGQL);
  private readonly _getRefTestByTokenGQL = inject(GetRefTestByTokenGQL);
  private readonly _saveRefTestProgressGQL = inject(SaveRefTestProgressGQL);
  private readonly _refTestTimeExtendedGQL = inject(RefTestTimeExtendedGQL);
  private readonly _refTestSessionLockGQL = inject(RefTestSessionLockGQL);
  private readonly _withdrawConsentGQL = inject(WithdrawConsentGQL);

  private readonly _saveProgressTrigger = new Subject<SaveProgressRequest>();
  private _sessionStarted = false;
  private _submission?: { token: string; selectedAnswerIds: string[]; language: string };
  private _submissionTimer?: ReturnType<typeof setTimeout>;
  private _polls = 0;
  private _submissionInProgress = false;
  private _submissionReconciliationInProgress = false;

  private _revision = 0;
  private _serverRevision?: string;
  private _confirmed?: string;
  private _uncertain?: string;
  private _retryCount = 0;
  private _retryTimer?: ReturnType<typeof setTimeout>;
  private _sample = 0;
  private _lastSync = 0;
  private _syncing = false;
  private _awaitingTiming = false;

  constructor() {
    this._destroyRef.onDestroy(() => {
      clearTimeout(this._retryTimer);
      clearTimeout(this._submissionTimer);
    });
    merge(fromEvent(window, 'online'), fromEvent(document, 'visibilitychange'))
      .pipe(takeUntilDestroyed(this._destroyRef))
      .subscribe(() => {
        if (document.hidden) return;
        if (this._store.startTime()) {
          this._store.updateRemainingTime();
          this.pauseSaves();
          this.syncTiming();
        } else if (this._store.saveStatus() === 'unsaved') this.save();
      });
    this._saveProgressTrigger
      .pipe(
        debounce((request) => (request.immediate ? of(0) : timer(500))),
        concatMap((request) => this.saveInternal(request).pipe(map((saved) => ({ request, saved })))),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe(({ request, saved }) => {
        const latest = request.revision === this._revision && request.token === this._store.token();
        if (latest && this.canSave()) {
          this._store.saveStatus.set(saved ? 'saved' : 'unsaved');
          if (saved) this._retryCount = 0;
          else if (this._retryCount < 3) {
            const delay = 1000 * 2 ** this._retryCount++;
            this._retryTimer = setTimeout(() => {
              if (this.canSave() && this._revision === request.revision) this.enqueueSave(true);
            }, delay);
          }
        }
        request.result?.next(latest && saved && this.canSave());
        request.result?.complete();
      });
  }

  acquireSessionAndStart(token: string): void {
    if (this._sessionStarted) return;
    this._sessionStarted = true;

    this._store.loading.set(true);

    this._getRefTestByTokenGQL
      .fetch({
        variables: { token, timingOnly: true },
        fetchPolicy: 'no-cache',
      })
      .pipe(
        // Start owns the validated question set. Only completed reviews need a full lookup.
        switchMap((result) => {
          const test = result.data?.refTestByToken;
          return test?.__typename === 'ParticipantRefTest' && test.status === 'COMPLETED'
            ? this._getRefTestByTokenGQL.fetch({ variables: { token }, fetchPolicy: 'no-cache' })
            : of(result);
        }),
        tap((result) => {
          const refTest = result.data?.refTestByToken;
          if (!refTest) {
            this._store.loading.set(false);
            this._store.error.set('general');
            return;
          }

          if (refTest.__typename !== 'ParticipantRefTest') {
            this._store.loading.set(false);
            this._store.error.set(toSnakeCase(refTest.__typename));
            return;
          }

          if (this.showReservation(token, refTest)) return;
          if (refTest.status === 'COMPLETED') {
            this.restoreCompleted(token, refTest);
            this._store.loading.set(false);
            return;
          }

          this.acquireSessionLockAndStart(token);
        }),
        catchError(() => {
          this._store.loading.set(false);
          this._store.error.set('general');
          return EMPTY;
        }),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe();
  }

  private acquireSessionLockAndStart(token: string): void {
    const sessionId = crypto.randomUUID();

    this._refTestSessionLockGQL
      .subscribe({ variables: { token, sessionId } })
      .pipe(
        map((result) => result.data?.refTestSessionLock?.status),
        distinctUntilChanged(),
        tap((status) => {
          if (status === 'ACQUIRED') this.start(token);
          else if (status === 'BLOCKED') {
            this._store.loading.set(false);
            this._store.error.set('session_already_active');
          }
        }),
        catchError(() => {
          this._store.loading.set(false);
          this._store.error.set('general');
          return EMPTY;
        }),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe();
  }

  start(token: string): void {
    this._store.error.set(null);

    const sentAt = performance.now();
    runMutation<StartRefTestMutation, StartRefTestPayload | null>(
      this._startRefTestGQL.mutate({ fetchPolicy: 'no-cache', variables: { input: { token } } }),
      this._destroyRef,
      {
        onStart: () => this._store.loading.set(true),
        onSuccess: (data) => {
          if (data) this.handleStart(token, data, sentAt);
          else this._store.error.set('rules_questions_unavailable_error');
        },
        onError: () => this._store.error.set('general'),
        onComplete: () => this._store.loading.set(false),
      },
      (r) => r.data?.startRefTest ?? null,
    );
  }

  private handleStart(token: string, data: StartRefTestPayload, sentAt: number): void {
    const errors = data?.errors;
    if (errors && errors.length > 0) {
      this._store.error.set(toSnakeCase(errors[0].__typename!));
      return;
    }
    const refTest = data?.participantRefTest;
    if (!refTest?.questions || !refTest.numberOfQuestions ||
        refTest.questions.length !== refTest.numberOfQuestions ||
        refTest.questions.some((q) => !q?.id || !q.answers?.length) ||
        new Set(refTest.questions.map((q) => q?.id)).size !== refTest.numberOfQuestions) {
      this._store.error.set('rules_questions_unavailable_error');
      return;
    }

    this._revision++;
    this._awaitingTiming = false;
    this._uncertain = undefined;
    this._store.token.set(token);

    const questions = refTest.questions
      .filter((q) => !!q)
      .map(
        (q) =>
          ({
            id: q.id,
            phrase: q.phrase,
            answers: q.answers.map((a) => ({ id: a.id, phrase: a.phrase })),
          }) as QuestionModel,
      );

    this._serverRevision = refTest.progressRevision;
    this._confirmed = this.remoteSnapshot(refTest);
    this._store.initQuestions(questions);
    this._store.restoreProgress(
      refTest.selectedAnswerIds ?? [],
      refTest.currentQuestionIndex ?? 0,
      questions,
    );

    if (!refTest.startedAt || !refTest.deadlineUtc) {
      this._store.error.set('general');
      return;
    }
    this._lastSync = performance.now();
    this._store.setTimer(new Date(refTest.startedAt), refTest.maxTimeInMinutes,
      Date.parse(refTest.serverUtc), Date.parse(refTest.deadlineUtc), this._lastSync - sentAt);
    this.subscribeToTimeExtension(refTest.id);
  }

  tick(): void {
    this._store.updateRemainingTime();
    if (this._store.readOnly()) {
      this._store.showSubmitDialog.set(false);
      this.pauseSaves();
    }
    if (this._syncing || this._store.autoSubmitAttempted()) return;
    const age = performance.now() - this._lastSync;
    if (age >= 30000 || (this._store.timeRemainingSeconds() === 0 &&
        (!this._store.timingUncertain() || age >= 3000))) this.syncTiming();
  }

  private pauseSaves(): void {
    this._awaitingTiming = true;
    clearTimeout(this._retryTimer);
    if (this._store.saveStatus() === 'saving') this._store.saveStatus.set('unsaved');
  }

  private timingFailed(): void {
    this.pauseSaves();
    this._store.timingUncertain.set(true);
  }

  syncTiming(): void {
    const token = this._store.token();
    if (this._store.submissionState() || !token || !this._store.startTime() || this._store.completed() || this._store.withdrawalQueued() ||
        this._store.error() || this._submission) return;
    if (this._store.readOnly()) this.pauseSaves();
    const sample = ++this._sample;
    const sentAt = performance.now();
    this._syncing = true;
    const current = () => sample === this._sample && token === this._store.token() &&
      !this._store.completed() && !this._store.withdrawalQueued() && !this._submission;
    this._getRefTestByTokenGQL.fetch({
      variables: { token, timingOnly: true }, fetchPolicy: 'no-cache',
      context: { queryDeduplication: false },
    }).pipe(
      timeout(8000),
      take(1),
      finalize(() => {
        if (sample === this._sample) {
          this._syncing = false;
          this._lastSync = performance.now();
        }
      }),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe({
      next: (response) => {
        if (!current()) return;
        const test = response.data?.refTestByToken;
        if (response.error || !test) {
          this.timingFailed();
          return;
        }
        if (test.__typename !== 'ParticipantRefTest') {
          this._store.error.set(toSnakeCase(test.__typename));
          return;
        }
        if (this.showReservation(token, test)) return;
        if (test.status === 'COMPLETED') {
          this.reconcileSubmission(token);
          return;
        }
        if (test.status !== 'IN_PROGRESS' || !test.deadlineUtc) {
          this._store.error.set('general');
          return;
        }
        const now = Date.parse(test.serverUtc);
        const deadline = Date.parse(test.deadlineUtc);
        if (!Number.isFinite(now) || !Number.isFinite(deadline)) {
          this.timingFailed();
          return;
        }
        const start = this._store.startTime()!;
        if (test.startedAt && Date.parse(test.startedAt) !== start.getTime()) {
          this._store.error.set('general');
          return;
        }
        this._store.setTimer(start, test.maxTimeInMinutes, now, deadline, performance.now() - sentAt);
        // Transit estimates must never cause early submission.
        if (now >= deadline) {
          if (this._store.beginAutoSubmit()) this.submit();
          return;
        }
        if (this._store.readOnly()) return;
        const recovering = this._awaitingTiming;
        this._awaitingTiming = false;
        // An extension also changes the row revision. Rebase only if the server still
        // has our previous snapshot or acknowledged the write whose response was lost.
        const persisted = this.remoteSnapshot(test);
        if (this._store.saveStatus() === 'saved' && persisted === this._confirmed && test.progressRevision) {
          this._serverRevision = test.progressRevision;
        }
        if (!recovering || this._store.saveStatus() !== 'unsaved') return;
        if (!test.progressRevision || (persisted !== this._confirmed && persisted !== this._uncertain)) {
          // A different session wrote progress. A retry must reconcile, never overwrite it.
          this._store.error.set('general');
          return;
        }
        this._confirmed = persisted;
        this._serverRevision = test.progressRevision;
        this._uncertain = undefined;
        const local = this.localProgress();
        if (persisted === this.remoteSnapshot({ ...local, progressLanguage: local.language })) {
          this._revision++;
          this._store.saveStatus.set('saved');
        } else this.save();
      },
      error: () => { if (current()) this.timingFailed(); },
    });
  }

  submit(): void {
    if (
      this._store.submissionState() ||
      this._submissionInProgress ||
      this._submissionReconciliationInProgress ||
      this._store.completed()
    ) {
      return;
    }

    const token = this._store.token();
    if (!token) return;

    clearTimeout(this._retryTimer);
    const submission = (this._submission ??= {
      token,
      selectedAnswerIds: this._store.getSelectedAnswerIds(),
      language: this._store.currentLanguage() ?? 'en',
    });

    runMutation<CompleteRefTestMutation, CompleteRefTestPayload>(
      this._completeRefTestGQL.mutate({
        variables: { input: submission },
      }),
      this._destroyRef,
      {
        onStart: () => {
          this._submissionInProgress = true;
          // Close the confirm dialog as soon as the participant confirms; the results page
          // only replaces the spinner once the server has accepted the submission.
          this._store.showSubmitDialog.set(false);
          this._store.error.set(null);
          this._store.loading.set(true);
        },
        onSuccess: (refTest) => {
          // A null payload means the server rejected the submission (an expired time limit, or
          // input it refused), not that nothing happened. Without this the participant sees the
          // spinner stop and no change at all.
          if (refTest) {
            this._store.complete(refTest);
            this._submission = undefined;
          } else this.reconcileSubmission(token);
        },
        onError: () => this.reconcileSubmission(token),
        onComplete: () => {
          this._submissionInProgress = false;
          if (!this._submissionReconciliationInProgress) this._store.loading.set(false);
        },
      },
      (r) => r.data?.completeRefTest?.participantRefTest ?? null,
    );
  }

  private restoreCompleted(token: string, refTest: ParticipantRefTestByToken): void {
    const questions =
      refTest.questions
        ?.filter((q) => !!q)
        .map(
          (q) =>
            ({
              id: q.id,
              number: q.number,
              phrase: q.phrase,
              answers: q.answers.map((a) => ({
                id: a.id,
                number: a.number,
                phrase: a.phrase,
                isCorrect: a.isCorrect,
              })),
            }) as QuestionModel,
        ) ?? [];

    if (this._store.saveStatus() !== 'saved' || this._submission) {
      const received = new Set(refTest.selectedAnswerIds ?? []);
      const local = this._submission?.selectedAnswerIds ?? this._store.getSelectedAnswerIds();
      this._store.unsubmittedChanges.set(local.length !== received.size || local.some((id) => !received.has(id)));
    }
    this._store.restoreCompletedReview(questions, refTest.selectedAnswerIds ?? []);
    this._store.restoreCompletedResult(token, {
      questionScore: refTest.questionScore,
      questionTotal: refTest.questionTotal,
      answerScore: refTest.answerScore,
      answerTotal: refTest.answerTotal,
      percentage: refTest.percentage,
      sendResultsAutomatically: refTest.sendResultsAutomatically,
      resultsSent: refTest.resultsSent,
    });
    this._store.error.set(null);
    this._submission = undefined;
  }

  private showReservation(token: string, test: ParticipantRefTestByToken): boolean {
    if (!test.submissionPending && !test.submissionFailed) return false;
    this.pauseSaves();
    this._store.token.set(token);
    this._store.loading.set(false);
    this._store.error.set(null);
    this._store.submissionState.set(test.submissionFailed ? 'failed' : 'pending');
    clearTimeout(this._submissionTimer);
    if (test.submissionPending && this._polls++ < 5) {
      this._submissionTimer = setTimeout(() => this.checkSubmission(), 5000);
    }
    return true;
  }

  checkSubmission(): void {
    const token = this._store.token();
    if (!token || !this._store.submissionState() || this._submissionReconciliationInProgress ||
        this._store.withdrawalQueued()) return;
    clearTimeout(this._submissionTimer);
    this.reconcileSubmission(token);
  }

  private reconcileSubmission(token: string): void {
    this._submissionReconciliationInProgress = true;
    this._store.error.set(null);
    this._store.loading.set(true);

    this._getRefTestByTokenGQL
      .fetch({
        variables: { token },
        fetchPolicy: 'no-cache',
      })
      .pipe(
        timeout(8000),
        map((result) => result.data?.refTestByToken),
        tap((refTest) => {
          if (this._store.withdrawalQueued()) return;
          if (refTest?.__typename === 'ParticipantRefTest' && this.showReservation(token, refTest)) return;
          if (refTest?.__typename === 'ParticipantRefTest' && refTest.status === 'COMPLETED') {
            this.restoreCompleted(token, refTest);
          } else {
            if (this._store.submissionState()) {
              this._store.submissionState.set(null);
              this._store.error.set('general');
            } else this._store.error.set('submit_failed');
          }
        }),
        catchError(() => {
          if (!this._store.submissionState()) this._store.error.set('submit_failed');
          return EMPTY;
        }),
        finalize(() => {
          this._submissionReconciliationInProgress = false;
          this._store.loading.set(false);
        }),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe();
  }

  private canSave(): boolean {
    // The debounce or a retry can fire between the deadline and the next UI tick.
    this._store.updateRemainingTime();
    if (this._store.readOnly()) {
      this.pauseSaves();
      return false;
    }
    return !!this._store.token() && !this._awaitingTiming && !this._submission &&
      !this._submissionReconciliationInProgress && !this._store.withdrawing() && !this._store.error();
  }

  private remoteSnapshot(data: {
    currentQuestionIndex?: number | null;
    selectedAnswerIds?: string[] | null;
    progressLanguage?: string | null;
  }): string {
    return JSON.stringify([data.currentQuestionIndex ?? 0, data.selectedAnswerIds ?? [], data.progressLanguage ?? null]);
  }

  private enqueueSave(immediate: boolean, result?: Subject<boolean>): void {
    clearTimeout(this._retryTimer);
    if (!this.canSave()) {
      result?.next(false);
      result?.complete();
      return;
    }
    const input = this.localProgress();
    if (this._store.saveStatus() !== 'unsaved') this._store.saveStatus.set('saving');
    this._saveProgressTrigger.next({
      immediate, result, input, token: this._store.token(), revision: ++this._revision,
    });
  }

  private localProgress(): SaveProgressRequest['input'] {
    return {
      currentQuestionIndex: this._store.currentQuestionIndex(),
      selectedAnswerIds: this._store.getSelectedAnswerIds(),
      language: this._store.currentLanguage() ?? 'en',
    };
  }

  triggerSave(): void {
    this._retryCount = 0;
    if (!this.canSave()) {
      // A late acknowledgment must never clear a newer edit, even before a
      // request can be scheduled (for example during an online timing check).
      this._revision++;
      this._store.saveStatus.set('unsaved');
      return;
    }
    this.enqueueSave(false);
  }

  private saveInternal(request: SaveProgressRequest): Observable<boolean> {
    const { token, input, revision } = request;
    const valid = () => this.canSave() && this._store.token() === token;
    if (!valid() || revision !== this._revision) return of(false);
    const snapshot = JSON.stringify([input.currentQuestionIndex, input.selectedAnswerIds, input.language]);
    // A previous serialized request may have acknowledged this exact snapshot
    // while a reconnect was waiting for it to finish.
    if (this._uncertain === undefined && this._confirmed === snapshot) return of(true);
    const send = () => {
      if (!valid() || revision !== this._revision) return of(false);
      this._uncertain = snapshot;
      return this._saveRefTestProgressGQL.mutate({
        fetchPolicy: 'no-cache',
        variables: { input: { ...input, token, expectedRevision: this._serverRevision } },
      }).pipe(
        filter((result) => !result.loading),
        take(1),
        map((result) => {
          const ack = result.data?.saveRefTestProgress?.participantRefTest;
          if (!valid() || result.error || !ack?.progressRevision || this.remoteSnapshot(ack) !== snapshot) return false;
          this._serverRevision = ack.progressRevision;
          this._confirmed = snapshot;
          this._uncertain = undefined;
          return true;
        }),
      );
    };

    // Response loss may mean the write committed. Only rebase when the server still
    // has our previous snapshot or the one whose acknowledgment went missing.
    const save = this._uncertain === undefined ? send() : this._getRefTestByTokenGQL.fetch({
      variables: { token, timingOnly: true }, fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    }).pipe(
      take(1),
      switchMap((response) => {
        if (!valid() || response.error) return of(false);
        const remote = response.data?.refTestByToken;
        if (!remote) return of(false);
        if (remote.__typename !== 'ParticipantRefTest') {
          this._store.error.set(toSnakeCase(remote.__typename));
          return of(false);
        }
        if (this.showReservation(token, remote)) return of(false);
        if (remote.status === 'COMPLETED') {
          this.reconcileSubmission(token);
          return of(false);
        }
        if (remote.status !== 'IN_PROGRESS' || !remote.progressRevision ||
            (this._store.startTime() && Date.parse(remote.startedAt ?? '') !== this._store.startTime()?.getTime())) {
          this._store.error.set('general');
          return of(false);
        }
        const persisted = this.remoteSnapshot(remote);
        if (persisted !== this._confirmed && persisted !== this._uncertain) {
          this._retryCount = 3;
          return of(false);
        }
        this._confirmed = persisted;
        this._serverRevision = remote.progressRevision;
        this._uncertain = undefined;
        return persisted === snapshot ? of(true) : send();
      }),
    );
    return save.pipe(timeout(10000), defaultIfEmpty(false), catchError(() => of(false)));
  }

  flushPendingSave(): Observable<boolean> {
    if (!this._store.token()) return of(true);
    return new Observable<boolean>((subscriber) => {
      const result = new Subject<boolean>();
      const subscription = result.pipe(take(1)).subscribe(subscriber);
      this.enqueueSave(true, result);
      return subscription;
    });
  }

  save(): void {
    this._retryCount = 0;
    this.enqueueSave(true);
  }

  private subscribeToTimeExtension(refTestId: string): void {
    this._refTestTimeExtendedGQL
      .subscribe({ variables: { id: refTestId } })
      .pipe(
        map((r) => r.data?.refTestTimeExtended?.newMaxTimeInMinutes),
        tap((minutes) => { if (minutes) this.syncTiming(); }),
        catchError(() => {
          this._store.timingUncertain.set(true);
          return EMPTY;
        }),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe();
  }

  withdrawConsent(): void {
    const token = this._store.token();
    if (!token) return;

    this._store.withdrawError.set(false);

    runMutation<WithdrawConsentMutation, WithdrawConsentPayload | null>(
      this._withdrawConsentGQL.mutate({ variables: { input: { token } } }),
      this._destroyRef,
      {
        onStart: () => this._store.withdrawing.set(true),
        onSuccess: (payload) => {
          const errors = payload?.errors;
          if (!payload?.boolean || (errors && errors.length > 0)) {
            this._store.withdrawError.set(true);
            return;
          }
          this._store.showWithdrawDialog.set(false);
          this._store.withdrawalQueued.set(true);
        },
        onError: () => this._store.withdrawError.set(true),
        onComplete: () => this._store.withdrawing.set(false),
      },
      (r) => r.data?.withdrawConsent ?? null,
    );
  }
}
