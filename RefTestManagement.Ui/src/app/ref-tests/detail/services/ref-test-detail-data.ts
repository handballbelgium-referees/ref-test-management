import { computed, DestroyRef, DOCUMENT, inject, Service, Signal, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { Router } from '@angular/router';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { Apollo, QueryRef } from 'apollo-angular';
import { catchError, concat, defer, EMPTY, filter, finalize, ignoreElements, Observable, startWith, Subject, switchMap, takeUntil, tap, throwError, timer } from 'rxjs';
import {
  ExtendRefTestTimeGQL,
  ExtendRefTestTimeInput,
  GetRefTestByIdGQL,
  GetRefTestByIdQuery,
  GetRefTestByIdQueryVariables,
  RecipientCorrectionOutcome,
  RefTestUpdatedGQL,
  RefTestUpdatedSubscription,
  RegenerateRefTestTokenGQL,
  RegenerateRefTestTokenInput,
  ResetRefTestsGQL,
  ResetRefTestsInput,
  ReviveRefTestsGQL,
  ReviveRefTestsInput,
  SendRefTestInvitationsGQL,
  SendRefTestResultsGQL,
  UpdateRefTestConfigurationGQL,
  UpdateRefTestConfigurationInput,
  UpdateRefTestDetailsGQL,
  UpdateRefTestDetailsInput,
  UpdateRefTestDetailsMutation,
  UpdateRefTestNotificationSettingsGQL,
  UpdateRefTestNotificationSettingsInput,
} from '../../../../../graphql/generated';
import { Permissions } from '../../../auth/models/permissions';
import { Auth } from '../../../auth/services/auth';
import { PermissionsService } from '../../../auth/services/permissions';
import { StaffRequestInterrupted } from '../../../auth/services/staff-transport';
import { ErrorReporter } from '../../../services/error-reporter';
import { FeatureCapabilities } from '../../../services/feature-capabilities';
import { MutationCallbacks, runMutation } from '../../../shared/utils/apollo-utils';
import { RefTestCacheUpdater } from '../../services/ref-test-cache-updater';
import { invalidatesResult } from '../../services/ref-test-cache-planner';
import { featureErrorKey, refTestAccessDenied } from '../../services/ref-test-data';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

/** Fields safe to retain in an ordinary editor while field-specific grants change. */
export function detailBase(row: RefTest): RefTest {
  return { ...row, questions: undefined, selectedAnswerIds: undefined, publication: null, canReschedule: undefined };
}

// Never pass transport messages, field values or exception details to the editor.
function correctionError(error: unknown): Error {
  if (error instanceof StaffRequestInterrupted) return error;
  if (refTestAccessDenied(error)) {
    // A field resolver can lose authorization after the parent has committed.
    if (CombinedGraphQLErrors.is(error) && error.errors.some(e => (e.path?.length ?? 0) > 1)) {
      return Object.assign(new Error('REFTEST_OUTCOME_UNKNOWN'), { refreshPermissions: true });
    }
    return new Error('REFTEST_FORBIDDEN');
  }
  if (CombinedGraphQLErrors.is(error) && error.errors.length === 1) {
    const code = error.errors[0].extensions?.['code'];
    if (typeof code === 'string' && [
      'RECIPIENT_CONFIRMATION_REQUIRED', 'RECIPIENT_INVALID', 'RECIPIENT_REVIEW_REQUIRED',
      'RECIPIENT_STALE', 'RECIPIENT_INVITATION_UNAVAILABLE', 'REFTEST_WINDOW_CLOSED',
      'SETTINGS_UNAVAILABLE', 'FEATURE_DISABLED',
    ].includes(code)) return new Error(code);
  }
  return new Error('REFTEST_OUTCOME_UNKNOWN');
}

// Only this extra session-level denial leaves the rest of the RefTest authorized.
function missingSessionAccess(error: unknown): boolean {
  if (!CombinedGraphQLErrors.is(error) || error.errors.length !== 1) return false;
  const denial = error.errors[0];
  return denial.path?.join('.') === 'refTest.publication' &&
    denial.extensions?.['code'] === 'AUTH_NOT_AUTHORIZED' &&
    denial.extensions?.['scope'] === 'SESSION_PUBLICATION';
}

function retakeError(reason?: { errorCode: string; reopeningFingerprint?: string | null; answerKeyExposed?: boolean | null }): Error {
  return Object.assign(new Error(reason?.errorCode ?? 'REFTEST_FAILED'), {
    reopeningFingerprint: reason?.reopeningFingerprint,
    answerKeyExposed: reason?.answerKeyExposed,
  });
}

@Service()
export class RefTestDetailData {
  private readonly _getRefTestByIdGQL = inject(GetRefTestByIdGQL);
  private readonly _permissions = inject(PermissionsService);
  private readonly auth = inject(Auth);
  private readonly features = inject(FeatureCapabilities);
  private readonly document = inject(DOCUMENT);
  readonly manualUpdates = signal(false);
  readonly canReview = computed(() => this.features.has('StaffQuestionReview') &&
    this._permissions.hasPermission(Permissions.RefTests.ViewDetailQuestions));
  private readonly _sendInvitationsGQL = inject(SendRefTestInvitationsGQL);
  private readonly _sendResultsGQL = inject(SendRefTestResultsGQL);
  private readonly _resetRefTestsGQL = inject(ResetRefTestsGQL);
  private readonly _reviveRefTestsGQL = inject(ReviveRefTestsGQL);
  private readonly _refTestUpdatedGQL = inject(RefTestUpdatedGQL);
  private readonly _updateRefTestDetailsGQL = inject(UpdateRefTestDetailsGQL);
  private readonly _updateRefTestConfigurationGQL = inject(UpdateRefTestConfigurationGQL);
  private readonly _updateRefTestNotificationSettingsGQL = inject(
    UpdateRefTestNotificationSettingsGQL,
  );
  private readonly _extendRefTestTimeGQL = inject(ExtendRefTestTimeGQL);
  private readonly _regenerateRefTestTokenGQL = inject(RegenerateRefTestTokenGQL);

  private readonly _router = inject(Router);
  private readonly _errorReporter = inject(ErrorReporter);
  private readonly _cacheUpdater = inject(RefTestCacheUpdater);

  private readonly _refTestId = signal<string>('');
  private readonly stop = new Subject<void>();
  private readonly resume = signal(0);
  private paused = false;
  readonly retired = signal(false);
  private targetGeneration = 0;
  readonly refTestId = this._refTestId.asReadonly();

  /* ------------------------------------------------------------------------ */
  /* Query                                                                 */
  /* ------------------------------------------------------------------------ */

  private _queryRef?: QueryRef<GetRefTestByIdQuery, GetRefTestByIdQueryVariables>;

  readonly canViewSession = computed(() =>
    this._permissions.hasPermission(Permissions.RefTests.ViewExamSession) &&
    this._permissions.hasPermission(Permissions.RefTests.ViewList));
  private readonly _variables = computed(() => ({
    id: this._permissions.hasPermission(Permissions.RefTests.ViewDetail) ? this._refTestId() : '',
    skipQuestions: !this.canReview(),
    includeScheduleAction: this.features.has('MoveAttemptWindow') && this._permissions.hasPermission(Permissions.RefTests.Reschedule),
    sessionAccess: this.canViewSession(),
  }), {
    equal: (a, b) => a.id === b.id && a.skipQuestions === b.skipQuestions &&
      a.includeScheduleAction === b.includeScheduleAction && a.sessionAccess === b.sessionAccess,
  });

  private readonly _accepted = signal<{
    variables: GetRefTestByIdQueryVariables; revision: number; row: RefTest; redacted?: boolean;
  } | null>(null);

  constructor() {
    const destroy = inject(DestroyRef);
    const session = this.auth.session;
    if (session) {
      destroy.onDestroy(session.onSuspend(() => {
        this.paused = true;
        this.stop.next();
        this._queryRef = undefined;
      }));
      destroy.onDestroy(session.onReady(() => {
        if (!this.paused || this.retired()) return;
        this.paused = false;
        this.resume.update(epoch => epoch + 1);
      }));
      destroy.onDestroy(session.onRetire(() => {
        // The shell owns navigation. Never evict with revalidation or follow an old ID.
        this.retired.set(true);
        this.setRefTestId('');
        this._accepted.set(null);
        this.manualUpdates.set(false);
      }));
    }

    toObservable(computed(() => ({ variables: this._variables(), epoch: this.resume() }))).pipe(
      switchMap(({ variables }) => {
        const { id, skipQuestions, includeScheduleAction } = variables;
        if (this.retired()) return EMPTY;
        const accepted = this._accepted();
        const sameTarget = accepted && id && accepted.row.id === id &&
          accepted.revision === this._cacheUpdater.revision();
        if (skipQuestions && accepted?.variables.skipQuestions === false) {
          this._cacheUpdater.clearSchedules();
        }
        // A field-only change must not destroy the outlet or its unrelated drafts.
        // Never allow this redacted fallback to authorize a command.
        if (accepted && accepted.variables !== variables) {
          this._accepted.set(sameTarget
            ? { variables, row: detailBase(accepted.row), revision: this._cacheUpdater.readRevision(), redacted: true }
            : null);
        }
        if (!id || !this.canStartWatch()) return EMPTY;

        const ref = this._getRefTestByIdGQL.watch({
          variables: { id, skipQuestions, includeScheduleAction },
          errorPolicy: 'all',
          // Answer keys and selections stay local to this active authorized watch.
          // Late responses must not normalize them after staff navigate away.
          fetchPolicy: skipQuestions ? 'network-only' : 'no-cache',
          context: { queryDeduplication: false },
          // Keep the editor mounted during routine reads, but never trust a result from
          // before a completion, reset or permission change.
          notifyOnNetworkStatusChange: true,
        });
        this._queryRef = ref;
        this._cacheUpdater.setDetailQueryLoading(id, ref.getCurrentResult().loading);
        return ref.valueChanges.pipe(
          tap((result) => {
            this._cacheUpdater.setDetailQueryLoading(id, result.loading);
            const row = result.dataState === 'partial' ? undefined : result.data?.refTest;
            const denied = result.error && !(row?.__typename === 'RefTest' &&
              row.publication === null && missingSessionAccess(result.error));
            if (!result.loading && !denied && variables === this._variables() && row?.__typename === 'RefTest' && row.id === id) {
              // Never keep a previously normalized answer key or session publication
              // behind a projection after losing the corresponding field permission.
              this._accepted.set({
                variables, revision: this._cacheUpdater.readRevision(),
                row: {
                  ...row,
                  ...(skipQuestions ? { questions: undefined, selectedAnswerIds: undefined } : {}),
                  ...(!includeScheduleAction ? { canReschedule: undefined } : {}),
                  ...(row.publication?.examSessionId && !variables.sessionAccess ? { publication: null } : {}),
                },
              });
            }
            this._cacheUpdater.replayPendingEvents();
            if (denied || (!result.loading && (row?.__typename !== 'RefTest' || row.id !== id))) {
              throw result.error ?? new Error('Ref Test not found');
            }
          }),
          catchError(error => {
            if (variables !== this._variables() || error instanceof StaffRequestInterrupted) return EMPTY;
            if (!skipQuestions && featureErrorKey(error)) {
              this._cacheUpdater.clearSchedules();
              void this.features.refresh(true);
              return EMPTY;
            }
            this.clearDetail();
            return EMPTY;
          }),
          finalize(() => {
            if (this._queryRef === ref) this._queryRef = undefined;
            if (this.paused || this.retired()) return;
            this._cacheUpdater.setDetailQueryLoading(id, false);
            this._cacheUpdater.replayPendingEvents();
          }),
          takeUntil(this.stop),
        );
      }),
      takeUntilDestroyed(destroy),
    ).subscribe();
  }

  private canStartWatch(): boolean {
    if (this.auth.session?.locked()) this.paused = true;
    return !this.paused && !this.retired();
  }

  readonly loading = computed(() => {
    const accepted = this._accepted();
    return !accepted || accepted.row.id !== this._variables().id ||
      accepted.revision !== this._cacheUpdater.revision();
  });
  readonly reconcilingFields = computed(() => this._accepted()?.redacted || this._accepted()?.variables !== this._variables());
  readonly refTestData = computed(() => {
    const row = (this.loading() ? undefined : this._accepted()?.row) as RefTest;
    // Narrow synchronously, before the next watch or even the next render starts.
    return row && this.reconcilingFields() ? detailBase(row) : row;
  });

  /* ------------------------------------------------------------------------ */
  /* Setters                                                                 */
  /* ------------------------------------------------------------------------ */

  setRefTestId(id: string): void {
    if (id && this.retired()) return;
    if (this._refTestId() !== id) this.targetGeneration++;
    this._refTestId.set(id);
  }

  clearDetail(): void {
    if (this.retired()) return;
    this.setRefTestId('');
    this._cacheUpdater.clearSchedules();
    void this._router.navigate(['/ref-tests']);
  }

  refreshSchedules(): void {
    if (this._refTestId() && !this.paused) this._cacheUpdater.invalidateSchedules();
  }

  refreshDetail(): void {
    if (this._refTestId() && !this.paused) this._cacheUpdater.refreshActiveDetail();
  }

  // The existing edit mutations return partial rows without the new concurrency version.
  private afterEdit(row: { id: string } | null | undefined, changesSchedule = false): void {
    if (!row) throw new Error('REFTEST_FAILED');
    if (changesSchedule) this.refreshSchedules();
    else this.refreshDetail();
  }

  /* ------------------------------------------------------------------------ */
  /* Mutations (Public API)                                                   */
  /* ------------------------------------------------------------------------ */

  // The transport classifies a dispatched write as uncertain when interrupted.
  // Also reject callbacks already queued by Apollo before that cancellation.
  private mutate<TData, TResult>(
    request: Observable<Apollo.MutateResult<TData>>,
    destroy: DestroyRef,
    callbacks: MutationCallbacks<TResult>,
    mapResult?: (result: Apollo.MutateResult<TData>) => TResult,
  ) {
    const lifetime = this.auth.session?.lifetime;
    const guard = () => {
      if (lifetime?.aborted || this.paused || this.retired()) throw new StaffRequestInterrupted();
    };
    const guarded = defer(() => {
      guard();
      return request.pipe(tap({ next: guard, error: guard, complete: guard }));
    });
    return runMutation(guarded, destroy, callbacks, mapResult);
  }

  private unavailable<T>(destroyRef: DestroyRef, callbacks: MutationCallbacks<T>) {
    return this.mutate(throwError(() => new Error('FEATURE_DISABLED')), destroyRef, callbacks);
  }

  private canReplace(schedule: ResetRefTestsInput['replacementSchedule']): boolean {
    return !schedule || (this.features.has('MoveAttemptWindow') &&
      (schedule.mode === 'DISABLED' || !!this.refTestData()?.sendInvitationsAutomatically ||
        (this.features.has('ChangeNotifications') && this.features.has('NewAutoInvitations'))));
  }

  readonly canReplaceLink = computed(() => !this.refTestData()?.invitationSent ||
    this.features.has('DispatchInvitations'));
  readonly canRotateLink = computed(() => this.features.has('RotateLink') && this.canReplaceLink() &&
    (!this.refTestData()?.invitationSent || this.features.has('RequestInvitations')));

  sendInvitations(
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<string[]> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    if (!this.features.has('RequestInvitations') || !this.features.has('DispatchInvitations')) {
      return this.unavailable(destroyRef, callbacks);
    }
    return this.mutate(
      this._sendInvitationsGQL.mutate({ variables: { input: { ids: [this._refTestId()] } } }),
      destroyRef,
      callbacks,
      (r) => r.data?.sendInvitations?.sendInvitationsResult?.sentRefTests.map((s) => s.id) ?? [],
    );
  }

  sendResults(
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<string[]> = {},
    requestId: string = crypto.randomUUID(),
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    if (!this.features.has('RequestResults')) return this.unavailable(destroyRef, callbacks);
    return this.mutate(
      this._sendResultsGQL.mutate({
        variables: { input: { ids: [this._refTestId()], requestId } }, fetchPolicy: 'no-cache',
      }),
      destroyRef,
      callbacks,
      (r) => {
        const result = r.data?.sendResults?.sendResultsResult;
        if (!result?.successfullySent) throw new Error(result?.errors[0]?.errorCode ?? 'REFTEST_SEND_FAILED');
        return result.sentRefTests.map((row) => row.id);
      },
    );
  }

  resetRefTests(
    input: Omit<ResetRefTestsInput, 'ids'>,
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<{ successCount: number; failedCount: number }> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    const hard = input.resetType === 'HARD';
    if (!this.features.has(hard ? 'HardReset' : 'SoftReset') || !this.canReplace(input.replacementSchedule) ||
        (hard ? !this.canReplaceLink() : input.regenerateToken && !this.canRotateLink())) {
      return this.unavailable(destroyRef, callbacks);
    }
    const ids = [this._refTestId()];
    const lifetime = this.auth.session?.lifetime;
    return this.mutate(
      this._resetRefTestsGQL.mutate({
        variables: { input: { ...input, ids }, includeResults: this._cacheUpdater.canViewResults() },
        fetchPolicy: 'no-cache',
        update: (_, { data }) => {
          if (!lifetime?.aborted && data?.resetRefTests?.resetRefTestsResult?.successfullyReset) this._cacheUpdater.invalidateResults();
        },
      }),
      destroyRef,
      callbacks,
      (r) => {
        const res = r.data?.resetRefTests?.resetRefTestsResult;
        // A per-item refusal is a failed single command. Keep the dialog and its draft open.
        if (!res?.successfullyReset) throw retakeError(res?.errors[0]);
        return {
          successCount: res?.successfullyReset ?? 0,
          failedCount: res?.failed ?? 0,
        };
      },
    );
  }

  reviveRefTests(
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<{ successCount: number; failedCount: number }> = {},
    input: Omit<ReviveRefTestsInput, 'ids'> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    if (!this.features.has('Revive') || !this.canReplaceLink() || !this.canReplace(input.replacementSchedule)) {
      return this.unavailable(destroyRef, callbacks);
    }
    const ids = [this._refTestId()];
    const transition = this._cacheUpdater.beginTransition('RefTestRevived', ids);
    return this.mutate(
      this._reviveRefTestsGQL.mutate({
        variables: { input: { ...input, ids } },
        update: (_, { data }) =>
          transition.confirm(data?.reviveRefTests?.reviveRefTestsResult?.revivedRefTests),
      }),
      destroyRef,
      transition.cancelOnError(callbacks),
      (r) => {
        const res = r.data?.reviveRefTests?.reviveRefTestsResult;
        if (!res?.successfullyRevived) throw retakeError(res?.errors[0]);
        if (input.replacementSchedule) this.refreshSchedules();
        else this.refreshDetail();
        return {
          successCount: res?.successfullyRevived ?? 0,
          failedCount: res?.failed ?? 0,
        };
      },
    );
  }

  editParticipantDetails(
    input: UpdateRefTestDetailsInput,
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<RecipientCorrectionOutcome> = {},
  ) {
    const subject = this.auth.user()?.sub;
    const grants = this._permissions.permissions();
    const allowed = () => !!subject && subject === this.auth.user()?.sub &&
      this.auth.authenticationState().status === 'authenticated' && grants === this._permissions.permissions() &&
      this._permissions.hasPermission(Permissions.RefTests.ViewDetail) &&
      this._permissions.hasPermission(Permissions.RefTests.UpdateDetails);
    const target = this._refTestId();
    const generation = this.targetGeneration;
    const current = () => generation === this.targetGeneration && allowed();
    const reject = (code: string) => this.mutate<UpdateRefTestDetailsMutation, RecipientCorrectionOutcome>(
      throwError(() => new Error(code)), destroyRef, callbacks,
    );
    if (!allowed()) return reject('REFTEST_FORBIDDEN');
    const shown = this.refTestData();
    if (!shown || target !== input.id || shown.id !== input.id ||
        input.expectedVersion == null || shown.version !== input.expectedVersion) {
      this.refreshSchedules();
      return reject('RECIPIENT_STALE');
    }
    if (input.resendInvitation && (!shown.invitationSent ||
        !this._permissions.hasPermission(Permissions.RefTests.SendInvitations) ||
        !this.features.has('RequestInvitations') || !this.features.has('DispatchInvitations'))) {
      return reject('RECIPIENT_INVITATION_UNAVAILABLE');
    }

    // The server may have committed even if the response or the initiating view disappears.
    const lifetime = this.auth.session?.lifetime;
    let refresh = true;
    const request = defer(() => this._updateRefTestDetailsGQL.mutate({
      variables: { input }, fetchPolicy: 'no-cache',
    })).pipe(
      catchError(error => throwError(() => correctionError(error))),
      startWith({ loading: true } as Apollo.MutateResult<UpdateRefTestDetailsMutation>),
      finalize(() => { if (refresh && !lifetime?.aborted && !this.paused && !this.retired()) this._cacheUpdater.invalidateSchedules(); }),
    );
    return this.mutate<UpdateRefTestDetailsMutation, RecipientCorrectionOutcome>(
      request, destroyRef, {
        ...callbacks,
        onSuccess: outcome => { if (current()) callbacks.onSuccess?.(outcome); },
        onError: error => {
          if (!current()) return;
          refresh = !(error instanceof Error) ||
            ['RECIPIENT_STALE', 'REFTEST_OUTCOME_UNKNOWN'].includes(error.message);
          callbacks.onError?.(error);
          if (error instanceof Error && 'refreshPermissions' in error) this._permissions.refresh();
        },
      },
      result => {
        if (!current()) throw new Error('REFTEST_OUTCOME_UNKNOWN');
        if (result.error) throw correctionError(result.error);
        const payload = result.data?.updateRefTestDetails;
        if (payload?.errors?.length) throw new Error('RECIPIENT_STALE');
        const row = payload?.refTest;
        if (row?.id !== target || !row.recipientCorrectionOutcome) throw new Error('REFTEST_OUTCOME_UNKNOWN');
        return row.recipientCorrectionOutcome;
      },
    );
  }

  updateRefTestConfiguration(
    input: UpdateRefTestConfigurationInput,
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<void> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    if (!this.features.has('ChangeConfiguration') ||
      (input.randomQuestions && !this.features.has('RedrawQuestions')) ||
      (input.specificQuestionNumbers && !this.features.has('ChooseQuestions'))) {
      return this.unavailable(destroyRef, callbacks);
    }
    return this.mutate(
      this._updateRefTestConfigurationGQL.mutate({ variables: { input }, fetchPolicy: 'no-cache' }),
      destroyRef,
      callbacks,
      (r) => this.afterEdit(r.data?.updateRefTestConfiguration.refTest),
    );
  }

  updateRefTestNotificationSettings(
    input: UpdateRefTestNotificationSettingsInput,
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<void> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    const test = this.refTestData();
    const invite = input.sendInvitationsAutomatically && !test?.sendInvitationsAutomatically;
    const results = input.sendResultsAutomatically && !test?.sendResultsAutomatically;
    if ((invite || results) && (!this.features.has('ChangeNotifications') ||
      (invite && !this.features.has('NewAutoInvitations')) || (results && !this.features.has('NewAutoResults')))) {
      return this.unavailable(destroyRef, callbacks);
    }
    return this.mutate(
      this._updateRefTestNotificationSettingsGQL.mutate({ variables: { input } }),
      destroyRef,
      callbacks,
      (r) => this.afterEdit(r.data?.updateRefTestNotificationSettings.refTest, true),
    );
  }

  extendRefTestTime(
    input: ExtendRefTestTimeInput,
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<void> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    if (!this.features.has('GrantExtraTime')) return this.unavailable(destroyRef, callbacks);
    return this.mutate(
      this._extendRefTestTimeGQL.mutate({ variables: { input } }),
      destroyRef,
      callbacks,
      (r) => this.afterEdit(r.data?.extendRefTestTime.refTest),
    );
  }

  regenerateRefTestToken(
    input: RegenerateRefTestTokenInput,
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<void> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    if (!this.canRotateLink() || !this._permissions.hasPermission(Permissions.RefTests.RegenerateToken)) {
      return this.unavailable(destroyRef, callbacks);
    }
    return this.mutate(
      this._regenerateRefTestTokenGQL.mutate({ variables: { input } }),
      destroyRef,
      callbacks,
      (r) => this.afterEdit(r.data?.regenerateRefTestToken.refTest),
    );
  }

  /* ------------------------------------------------------------------------ */
  /* Subscription + Cache Updates                                             */
  /* ------------------------------------------------------------------------ */

  public subscribeToRefTestUpdates(
    destroyRef: DestroyRef,
  ): Observable<Apollo.SubscribeResult<RefTestUpdatedSubscription>> {
    const stream = computed(() => ({ id: this._variables().id, live: this.features.has('StaffLiveUpdates'), epoch: this.resume() }),
      { equal: (a, b) => a.id === b.id && a.live === b.live && a.epoch === b.epoch });
    let previousId = '';
    let previousEpoch = 0;
    return toObservable(stream).pipe(
      switchMap(({ id, live, epoch }) => {
        this.manualUpdates.set(false);
        const restarting = previousId === id && epoch === previousEpoch;
        previousId = id;
        previousEpoch = epoch;
        if (!id || !this.canStartWatch()) return EMPTY;
        if (restarting) this._cacheUpdater.clearSchedules(true);
        const updates = !live ? EMPTY : this._refTestUpdatedGQL.subscribe({ variables: { id }, fetchPolicy: 'no-cache' }).pipe(
          tap((result) => {
            if (!this.features.has('StaffLiveUpdates') || this._variables().id !== id) return;
            if (result.error) throw result.error;
            const event = result.data?.refTestUpdated;
            if (event?.__typename === 'RefTestPublicationChanged' || event?.__typename === 'ExamSessionPublicationChanged') {
              if (this._variables().id === id) this.refreshDetail();
              return;
            }
            if (!event || !('id' in event)) return;

            if (this._variables().id !== event.id) return;
            if (event.__typename === 'RefTestRescheduled') {
              this.refreshSchedules();
              return;
            }

            this._cacheUpdater.setDetailQueryLoading(
              event.id,
              this._queryRef?.getCurrentResult().loading ?? false,
            );
            this._cacheUpdater.replayPendingEvents();
            const currentRefTest = this._queryRef?.getCurrentResult()?.data?.refTest;
            const before =
              currentRefTest?.__typename === 'RefTest' && currentRefTest.id === event.id
                ? currentRefTest
                : undefined;
            const handled = this._cacheUpdater.updateCacheFromSubscription(event, before, 'detail');
            if (!handled) {
              try {
                this._errorReporter.report('CLIENT_STREAM');
              } catch {
                // A reporting failure must not end a healthy subscription.
              }
              return;
            }

            if (event.__typename === 'RefTestDeleted') {
              // Keep the queued delete for replay against a late in-flight read.
              this.setRefTestId('');
              void this._router.navigate(['/ref-tests']);
            } else if (event.__typename === 'RefTestAnonymized') {
              this._accepted.set(null);
              this.refreshSchedules();
            } else if ((event.__typename !== 'RefTestResultSent' || this.canReview()) && !invalidatesResult(event.__typename)) {
              // Reconcile the cache transition first. Its event omits the version, dates and
              // schedule permissions that may have changed alongside the visible status.
              // A no-cache question watch also needs the updated delivery status.
              this.refreshDetail();
            }
          }),
          catchError(() => EMPTY),
        );
        // A terminated stream stays on bounded refresh until the next real access
        // transition. Do not reconnect to a refusing server in a loop.
        return concat(updates, defer(() => {
          if (this._variables().id !== id) return EMPTY;
          this.manualUpdates.set(true);
          if (live) this._cacheUpdater.clearSchedules(true);
          return timer(30_000, 30_000).pipe(
            filter(() => this.document.visibilityState === 'visible' && !this._queryRef?.getCurrentResult().loading),
            tap(() => this.refreshDetail()),
            ignoreElements(),
          );
        })).pipe(takeUntil(this.stop));
      }),
      takeUntilDestroyed(destroyRef),
    );
  }
}
