import { DOCUMENT } from '@angular/common';
import { DestroyRef, Service, inject } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Router } from '@angular/router';
import {
  EMPTY,
  Observable,
  Subject,
  catchError,
  concatMap,
  debounce,
  defaultIfEmpty,
  distinctUntilChanged,
  filter,
  finalize,
  from,
  fromEvent,
  map,
  merge,
  of,
  switchMap,
  take,
  takeUntil,
  takeWhile,
  tap,
  timer,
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
import { type NoticeRecheckReason, returnToRefTestWelcome, takeRefTestStartReceipt } from '../../ref-test-token-state';
import { Question as QuestionModel, RefTestResult } from './ref-test.models';
import { RefTestStore } from './ref-test.store';

type StartRefTestPayload = StartRefTestMutation['startRefTest'];
type CompleteRefTestPayload = CompleteRefTestMutation['completeRefTest']['participantRefTest'];
type ParticipantRefTestByToken = Extract<
  GetRefTestByTokenQuery['refTestByToken'],
  { __typename: 'ParticipantRefTest' }
>;
type WithdrawConsentPayload = WithdrawConsentMutation['withdrawConsent'];

function accessDenied(error: unknown): boolean {
  const failure = error as {
    statusCode?: number;
    status?: number;
    errors?: { extensions?: { code?: string } }[];
  } | null;
  return [401, 403].includes(failure?.statusCode ?? failure?.status ?? 0) ||
    !!failure?.errors?.some(e => ['AUTH_NOT_AUTHORIZED', 'AUTH_NOT_AUTHENTICATED', 'FORBIDDEN']
      .includes(e.extensions?.code ?? ''));
}

// Keep completion and a later token lookup identical without retaining the token response's
// participant data or questions in the score snapshot.
function participantResult(refTest: NonNullable<CompleteRefTestPayload>): RefTestResult {
  return {
    scoreAvailability: refTest.scoreAvailability ?? 'UNAVAILABLE',
    reviewAvailability: refTest.reviewAvailability ?? 'UNAVAILABLE',
    questionScore: refTest.questionScore,
    questionTotal: refTest.questionTotal,
    answerScore: refTest.answerScore,
    answerTotal: refTest.answerTotal,
    percentage: refTest.percentage,
    scoringOutcome: refTest.scoringOutcome,
    passingPercentage: refTest.passingPercentage,
    sendResultsAutomatically: refTest.sendResultsAutomatically,
    resultsSent: refTest.resultsSent,
  };
}

type SaveProgressRequest = {
  immediate: boolean;
  result?: Subject<boolean>;
};

@Service({ autoProvided: false })
export class RefTestFacade {
  private readonly _destroyRef = inject(DestroyRef);
  private readonly _store = inject(RefTestStore);
  private readonly _router = inject(Router);
  private readonly _document = inject(DOCUMENT);

  private readonly _startRefTestGQL = inject(StartRefTestGQL);
  private readonly _completeRefTestGQL = inject(CompleteRefTestGQL);
  private readonly _getRefTestByTokenGQL = inject(GetRefTestByTokenGQL);
  private readonly _saveRefTestProgressGQL = inject(SaveRefTestProgressGQL);
  private readonly _refTestTimeExtendedGQL = inject(RefTestTimeExtendedGQL);
  private readonly _refTestSessionLockGQL = inject(RefTestSessionLockGQL);
  private readonly _withdrawConsentGQL = inject(WithdrawConsentGQL);

  private readonly _saveProgressTrigger = new Subject<SaveProgressRequest>();
  private readonly _releaseSession = new Subject<void>();
  private readonly _identityChanged = new Subject<void>();
  private readonly _lockEnded = new Subject<void>();
  private _lockRecovery: 'reacquire' | 'stop' | null = null;
  private _sessionToken?: string;
  private readonly _refreshResults = new Subject<void>();
  private _submission?: { token: string; selectedAnswerIds: string[]; language: string };
  private _submissionInProgress = false;
  private _submissionReconciliationInProgress = false;

  constructor() {
    this._saveProgressTrigger
      .pipe(
        debounce((request) => (request.immediate ? of(0) : timer(500))),
        concatMap((request) => this.saveInternal().pipe(map((saved) => ({ request, saved })))),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe(({ request, saved }) => {
        request.result?.next(saved);
        request.result?.complete();
      });
  }

  private lookup(token: string) {
    // Neither a cached snapshot nor a request begun in the previous route can authorize a start.
    return this._getRefTestByTokenGQL.fetch({
      variables: { token },
      fetchPolicy: 'no-cache',
      context: { queryDeduplication: false },
    }).pipe(
      filter(result => !('loading' in result && result.loading)),
      take(1),
      map(result => {
        if (result.error) throw result.error;
        return result.data?.refTestByToken;
      }),
      defaultIfEmpty(null),
    );
  }

  acquireSessionAndStart(token: string): void {
    if (this._sessionToken === token) return;
    if (this._sessionToken) {
      this._identityChanged.next();
      this._releaseSession.next();
      this._store.reset();
      this._lockRecovery = null;
      this._submission = undefined;
    }
    this._sessionToken = token;

    this._store.loading.set(true);

    const noticeReceiptId = takeRefTestStartReceipt(this._router);
    this.lookup(token)
      .pipe(
        catchError(() => of(null)),
        takeUntil(this._releaseSession),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe((refTest) => {
        if (refTest?.__typename !== 'ParticipantRefTest') {
          this.returnToWelcome(token);
          return;
        }

        if (refTest.status === 'COMPLETED' && refTest.availability === 'COMPLETED') {
          this.restoreCompleted(token, refTest);
          this._store.loading.set(false);
          return;
        }

        // A reloaded session is not permission to start a pending exam. Conversely a
        // running exam with no saved answer is resumable even after the start cutoff.
        if (refTest.status === 'IN_PROGRESS' && refTest.availability === 'RUNNING') {
          this.acquireSessionLockAndStart(token, { id: refTest.id });
        } else if (noticeReceiptId && refTest.status === 'PENDING' && refTest.availability === 'READY') {
          this.acquireSessionLockAndStart(token, { id: refTest.id, noticeReceiptId });
        } else {
          this.returnToWelcome(token);
        }
      });
  }

  private returnToWelcome(token: string, reason?: NoticeRecheckReason): void {
    this._releaseSession.next();
    this._store.startRefused.set(true);
    void returnToRefTestWelcome(this._router, token, reason).catch(() => false).then((navigated) => {
      if (!navigated && !this._destroyRef.destroyed && this._sessionToken === token) {
        this._store.error.set('general');
        this._store.loading.set(false);
      }
    });
  }

  private acquireSessionLockAndStart(
    token: string, attempt: { id: string; noticeReceiptId?: string } | 'recover',
  ): void {
    const sessionId = crypto.randomUUID();
    let acquired = false;

    this._refTestSessionLockGQL
      .subscribe({ variables: { token, sessionId }, fetchPolicy: 'no-cache' })
      .pipe(
        map((result) => result.data?.refTestSessionLock?.status),
        distinctUntilChanged(),
        tap({
          next: status => {
            if (status === 'ACQUIRED') {
              acquired = true;
              if (attempt !== 'recover') {
                this.start(token, attempt.id, attempt.noticeReceiptId);
                // The lock subscription can live for the entire exam.
                delete attempt.noticeReceiptId;
              } else {
                this._store.error.set(null);
                this._store.loading.set(false);
              }
            } else if (status === 'BLOCKED') this.checkBlockedSession(token);
            else this.returnToWelcome(token);
          },
          // A server-side lease loss or revocation completes the stream without an error.
          // Observe it upstream of local teardown so leaving or submitting cannot restart it.
          complete: () => {
            if (this._store.completed() || this._store.withdrawalQueued() ||
                this._submissionInProgress || this._submissionReconciliationInProgress) return;
            if (!this._store.startTime()) return this.returnToWelcome(token, acquired ? 'uncertain' : undefined);
            this._store.loading.set(true);
            // A recovered lease can be lost again much later. Only stop an acquisition
            // loop if the replacement stream closed before it ever granted a lease.
            this._lockRecovery = attempt === 'recover' && !acquired ? 'stop' : 'reacquire';
            this._lockEnded.next();
          },
        }),
        catchError(() => {
          if (!this._store.startTime()) this.returnToWelcome(token, acquired ? 'uncertain' : undefined);
          else {
            this._lockRecovery = 'reacquire';
            this._store.error.set('general');
            this._store.loading.set(false);
          }
          return EMPTY;
        }),
        takeUntil(this._releaseSession),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe();
  }

  private recheckAccess(token: string) {
    return this.lookup(token).pipe(
      catchError((error: unknown) => of(accessDenied(error) ? 'denied' as const : null)),
    );
  }

  private checkBlockedSession(token: string): void {
    // Both a competing tab and a correction during refresh grace can produce BLOCKED.
    // Stop the stream before its completion can trigger another acquisition.
    this._releaseSession.next();
    this._store.loading.set(true);
    this.recheckAccess(token).pipe(
      takeUntil(this._releaseSession),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe(test => {
      if (test === 'denied' || (test && test.__typename !== 'ParticipantRefTest')) {
        this.discardResult(token);
      } else {
        this.blockSession();
      }
    });
  }

  private blockSession(): void {
    this._releaseSession.next();
    this._store.reset();
    this._store.startRefused.set(true);
    this._store.error.set('session_already_active');
  }

  private start(token: string, id: string, noticeReceiptId?: string): void {
    this._store.error.set(null);
    this._startRefTestGQL.mutate({
      variables: { input: { token, ...(noticeReceiptId && { noticeReceiptId }) } },
      fetchPolicy: 'no-cache',
      useMutationLoading: false,
    }).pipe(
      filter(result => !result.loading),
      take(1),
      map(result => result.error ? null : result.data?.startRefTest),
      defaultIfEmpty(null),
      catchError(() => of(null)),
      takeUntil(this._releaseSession),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe(data => {
      if (data?.errors?.length) {
        // The schedule, access or notice may have changed during the exchange or lock.
        const reason = data.errors.some(e => e.__typename === 'PrivacyNoticeChangedError') ? 'changed'
          : data.errors.some(e => e.__typename === 'PrivacyNoticeUnavailableError') ? 'unavailable'
          : undefined;
        this.returnToWelcome(token, reason);
      } else if (!this.installRunning(token, id, data?.participantRefTest)) {
        this.reconcileStart(token, id);
      }
    });
  }

  /** A lost response may follow a committed start. Read once under the same lease, never replay the click. */
  private reconcileStart(token: string, id: string): void {
    this.lookup(token).pipe(
      catchError(() => of(null)),
      takeUntil(this._releaseSession),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe(test => {
      if (test?.__typename === 'ParticipantRefTest' && test.id === id) {
        if (test.status === 'COMPLETED' && test.availability === 'COMPLETED') {
          this.restoreCompleted(token, test);
          return;
        }
        if (this.installRunning(token, id, test)) return;
      }
      this.returnToWelcome(token, 'uncertain');
    });
  }

  private installRunning(token: string, id: string, refTest?: StartRefTestPayload['participantRefTest']): boolean {
    const started = Date.parse(refTest?.startedAt ?? '');
    const now = Date.parse(refTest?.serverTimeUtc ?? '');
    if (
      refTest?.status !== 'IN_PROGRESS' || refTest.id !== id ||
      refTest.availability !== 'RUNNING' || !refTest.questions?.some(q => !!q) ||
      !Number.isFinite(refTest.maxTimeInMinutes) || refTest.maxTimeInMinutes <= 0 ||
      !Number.isFinite(started) || !Number.isFinite(now)
    ) return false;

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

    this._store.initQuestions(questions);
    this._store.restoreProgress(
      refTest.selectedAnswerIds ?? [],
      refTest.currentQuestionIndex ?? 0,
      questions,
    );

    this._store.setTimer(new Date(started), refTest.maxTimeInMinutes, now);
    this._store.loading.set(false);
    this.subscribeToTimeExtension(token);
    this.revalidateTimer(token, started);
    return true;
  }

  /** A sleeping tab may miss an extension, auto-completion or loss of access. */
  private revalidateTimer(token: string, started: number): void {
    const view = this._document.defaultView;
    if (!view) return;
    const refresh = merge(
      fromEvent(view, 'focus'),
      fromEvent(view, 'online'),
      fromEvent(this._document, 'visibilitychange'),
    ).pipe(filter(() => !this._document.hidden && !this._store.loading()));
    merge(refresh, this._lockEnded).pipe(
      switchMap(() => this.recheckAccess(token)),
      takeUntil(this._releaseSession),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe(test => {
      // Transport failures carry no decision. A submission owns its own reconciliation.
      if (this._submissionInProgress || this._submissionReconciliationInProgress ||
          this._store.completed() || this._store.withdrawalQueued()) return;
      if (test === 'denied') return this.discardResult(token);
      if (!test) {
        if (this._lockRecovery) {
          this._store.error.set('general');
          this._store.loading.set(false);
        }
        return;
      }
      if (test.__typename === 'ParticipantRefTest' &&
          test.status === 'COMPLETED' && test.availability === 'COMPLETED') {
        this.restoreCompleted(token, test);
        return;
      }
      if (test.__typename !== 'ParticipantRefTest' || test.status !== 'IN_PROGRESS' ||
          Date.parse(test.startedAt ?? '') !== started) {
        // A typed expiry is final, after the submission grace. A revoked credential or
        // a different attempt must not retain this attempt's questions or timer either.
        this.discardResult(token);
        return;
      }
      const now = Date.parse(test.serverTimeUtc);
      if (!Number.isFinite(now)) return;
      const minutes = Math.max(test.maxTimeInMinutes, this._store.maxTimeInMinutes());
      this._store.setTimer(new Date(started), minutes, now);
      // IN_PROGRESS + CLOSED still allows final submission. Keep the local answer set
      // and use the same one-shot guard as the timer tick instead of replacing it.
      if (test.availability === 'CLOSED' && this._store.timeRemainingSeconds() === 0 &&
          this._store.beginAutoSubmit()) this.submit();
      else if (this._lockRecovery) {
        // Check a repeated closure for a final result too, but do not loop on a lost lease.
        if (this._lockRecovery === 'stop') return this.blockSession();
        this._lockRecovery = null;
        this._store.loading.set(true);
        this.acquireSessionLockAndStart(token, 'recover');
      }
    });
  }

  submit(): void {
    if (
      this._submissionInProgress ||
      this._submissionReconciliationInProgress ||
      this._store.completed() ||
      this._store.withdrawalQueued()
    ) {
      return;
    }

    const token = this._store.token();
    if (!token) return;

    const submission = (this._submission ??= {
      token,
      selectedAnswerIds: this._store.getSelectedAnswerIds(),
      language: this._store.currentLanguage() ?? 'en',
    });

    runMutation<CompleteRefTestMutation, CompleteRefTestPayload>(
      this._completeRefTestGQL.mutate({
        variables: { input: submission },
        fetchPolicy: 'no-cache',
      }).pipe(takeUntil(this._releaseSession)),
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
          if (this._store.withdrawalQueued()) return;
          // A null payload means the server rejected the submission (an expired time limit, or
          // input it refused), not that nothing happened. Without this the participant sees the
          // spinner stop and no change at all.
          if (refTest) {
            this._releaseSession.next();
            this._store.complete(participantResult(refTest));
            this._submission = undefined;
            this.monitorPublication(token, refTest.id);
            // Only a credential-bound query can supply the released answer key.
            if (this._store.result()?.reviewAvailability === 'RELEASED') this.refreshResults();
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
    this._releaseSession.next();
    this.installResult(token, refTest);
    this._store.loading.set(false);
    this._store.error.set(null);
    this._submission = undefined;
    this.monitorPublication(token, refTest.id);
  }

  private installResult(token: string, refTest: ParticipantRefTestByToken): void {
    this._store.restoreCompletedResult(token, participantResult(refTest));
    if (this._store.result()?.reviewAvailability !== 'RELEASED') return;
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

    const complete = questions.length > 0 && questions.length === refTest.numberOfQuestions &&
      questions.every(q => q.answers.length > 0 && q.answers.every(a => typeof a.isCorrect === 'boolean'));
    if (complete) this._store.restoreCompletedReview(questions, refTest.selectedAnswerIds ?? []);
    else this._store.refreshFailed.set(true);
  }

  refreshResults(): void {
    this._refreshResults.next();
  }

  private monitorPublication(token: string, id: string): void {
    const view = this._document.defaultView;
    if (!view) return;
    const pending = () => {
      const state = this._store.result();
      return state?.scoreAvailability === 'PENDING' || state?.reviewAvailability === 'PENDING' ||
        (state?.reviewAvailability === 'RELEASED' && !this._store.questions().length);
    };
    // At most six automatic reads. The original invitation still works after polling ends.
    const poll = from([15, 30, 60, 120, 240, 300]).pipe(
      concatMap(seconds => timer(seconds * 1000)),
      takeWhile(pending),
      filter(() => !this._store.refreshing()),
    );
    merge(this._refreshResults, fromEvent(view, 'online'), fromEvent(view, 'focus'),
      fromEvent(this._document, 'visibilitychange'), pending() ? poll : EMPTY).pipe(
      switchMap(() => {
        if (this._document.hidden || this._store.token() !== token || !this._store.completed()) return EMPTY;
        this._store.refreshing.set(true);
        this._store.refreshFailed.set(false);
        return this.lookup(token).pipe(
          catchError((error: unknown) => {
            if (accessDenied(error)) this.discardResult(token);
            return of(null);
          }),
          finalize(() => this._store.refreshing.set(false)),
        );
      }),
      takeUntil(this._releaseSession),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe(test => {
      if (this._store.token() !== token || !this._store.completed()) return;
      if (!test) {
        this._store.refreshFailed.set(true);
        return;
      }
      if (test.__typename !== 'ParticipantRefTest' || test.id !== id ||
          test.status !== 'COMPLETED' || test.availability !== 'COMPLETED') {
        this.discardResult(token);
        return;
      }
      this.installResult(token, test);
    });
  }

  private discardResult(token: string): void {
    this._identityChanged.next();
    this._submission = undefined;
    this._store.reset();
    this._store.loading.set(true);
    this.returnToWelcome(token);
  }

  private reconcileSubmission(token: string): void {
    if (this._store.withdrawalQueued()) return;
    this._submissionReconciliationInProgress = true;
    this._store.error.set(null);
    this._store.loading.set(true);

    this.lookup(token)
      .pipe(
        tap((refTest) => {
          if (
            refTest?.__typename === 'ParticipantRefTest' &&
            refTest.status === 'COMPLETED' && refTest.availability === 'COMPLETED'
          ) {
            this.restoreCompleted(token, refTest);
          } else if (refTest && (refTest.__typename !== 'ParticipantRefTest' || refTest.status !== 'IN_PROGRESS')) {
            this.discardResult(token);
          } else {
            this._store.error.set('submit_failed');
          }
        }),
        catchError((error: unknown) => {
          if (accessDenied(error)) this.discardResult(token);
          else this._store.error.set('submit_failed');
          return EMPTY;
        }),
        takeUntil(this._releaseSession),
        finalize(() => {
          this._submissionReconciliationInProgress = false;
          if (!this._store.startRefused()) this._store.loading.set(false);
        }),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe();
  }

  triggerSave(): void {
    if (!this._store.token()) return;
    this._saveProgressTrigger.next({ immediate: false });
  }

  private saveInternal(): Observable<boolean> {
    const token = this._store.token();
    const lang = this._store.currentLanguage();

    if (!token || this._store.completed() || this._store.withdrawalQueued()) return of(true);

    return this._saveRefTestProgressGQL
      .mutate({
        fetchPolicy: 'no-cache',
        variables: {
          input: {
            token,
            currentQuestionIndex: this._store.currentQuestionIndex(),
            selectedAnswerIds: this._store.getSelectedAnswerIds(),
            language: lang ?? 'en',
          },
        },
      })
      .pipe(
        filter((result) => !result.loading),
        take(1),
        map(
          (result) =>
            !!result.data?.saveRefTestProgress?.participantRefTest && !result.error,
        ),
        defaultIfEmpty(false),
        catchError(() => of(false)),
      );
  }

  flushPendingSave(): Observable<boolean> {
    if (!this._store.token()) return of(true);

    return new Observable<boolean>((subscriber) => {
      const result = new Subject<boolean>();
      const resultSubscription = result.pipe(take(1)).subscribe(subscriber);
      this._saveProgressTrigger.next({ immediate: true, result });
      return resultSubscription;
    });
  }

  save(): void {
    this._saveProgressTrigger.next({ immediate: true });
  }

  private subscribeToTimeExtension(token: string): void {
    this._refTestTimeExtendedGQL
      .subscribe({ variables: { token }, fetchPolicy: 'no-cache' })
      .pipe(
        map((r) => r.data?.refTestTimeExtended?.newMaxTimeInMinutes),
        tap((minutes) => minutes && this._store.extendTime(minutes)),
        catchError(() => EMPTY),
        takeUntil(this._releaseSession),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe();
  }

  withdrawConsent(): void {
    const token = this._store.token();
    if (!token) return;

    this._store.withdrawError.set(false);

    runMutation<WithdrawConsentMutation, WithdrawConsentPayload | null>(
      this._withdrawConsentGQL.mutate({ variables: { input: { token } }, fetchPolicy: 'no-cache' })
        .pipe(takeUntil(this._identityChanged)),
      this._destroyRef,
      {
        onStart: () => this._store.withdrawing.set(true),
        onSuccess: (payload) => {
          const errors = payload?.errors;
          if (errors?.some(error => error.__typename === 'RefTestNotFoundError')) {
            this.discardResult(token);
            return;
          }
          if (!payload?.boolean || (errors && errors.length > 0)) {
            this._store.withdrawError.set(true);
            return;
          }
          this._releaseSession.next();
          this._submission = undefined;
          this._store.reset();
          this._store.withdrawalQueued.set(true);
        },
        onError: error => {
          if (accessDenied(error)) this.discardResult(token);
          else this._store.withdrawError.set(true);
        },
        onComplete: () => this._store.withdrawing.set(false),
      },
      (r) => r.data?.withdrawConsent ?? null,
    );
  }
}
