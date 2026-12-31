import { computed, DestroyRef, inject, Service, Signal, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import { Router } from '@angular/router';
import { Apollo, QueryRef } from 'apollo-angular';
import { catchError, EMPTY, finalize, Observable, of, switchMap, tap } from 'rxjs';
import {
  ExtendRefTestTimeGQL,
  ExtendRefTestTimeInput,
  GetRefTestByIdGQL,
  GetRefTestByIdQuery,
  GetRefTestByIdQueryVariables,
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
  UpdateRefTestNotificationSettingsGQL,
  UpdateRefTestNotificationSettingsInput,
} from '../../../../../graphql/generated';
import { Permissions } from '../../../auth/models/permissions';
import { PermissionsService } from '../../../auth/services/permissions';
import { ErrorReporter } from '../../../services/error-reporter';
import { MutationCallbacks, runMutation } from '../../../shared/utils/apollo-utils';
import { RefTestCacheUpdater } from '../../services/ref-test-cache-updater';
import { invalidatesResult } from '../../services/ref-test-cache-planner';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

@Service()
export class RefTestDetailData {
  private readonly _getRefTestByIdGQL = inject(GetRefTestByIdGQL);
  private readonly _permissions = inject(PermissionsService);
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
  readonly refTestId = this._refTestId.asReadonly();

  /* ------------------------------------------------------------------------ */
  /* Query                                                                 */
  /* ------------------------------------------------------------------------ */

  private _queryRef?: QueryRef<GetRefTestByIdQuery, GetRefTestByIdQueryVariables>;

  private readonly _variables = computed(() => ({
    id: this._permissions.hasPermission(Permissions.RefTests.ViewDetail) ? this._refTestId() : '',
    skipQuestions: !this._permissions.hasPermission(Permissions.RefTests.ViewDetailQuestions),
    includeScheduleAction: this._permissions.hasPermission(Permissions.RefTests.Reschedule),
  }), {
    equal: (a, b) => a.id === b.id && a.skipQuestions === b.skipQuestions &&
      a.includeScheduleAction === b.includeScheduleAction,
  });

  private readonly _accepted = signal<{ variables: GetRefTestByIdQueryVariables; revision: number } | null>(null);

  private readonly _queryResult = toSignal(
    toObservable(this._variables).pipe(
      switchMap((variables) => {
        const { id } = variables;
        this._accepted.set(null);
        if (!id) return of(null);

        const ref = this._getRefTestByIdGQL.watch({
          variables,
          fetchPolicy: 'network-only',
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
            if (!result.loading && !result.error && variables === this._variables()) {
              this._accepted.set({ variables, revision: this._cacheUpdater.readRevision() });
            }
            this._cacheUpdater.replayPendingEvents();
            if (result.error || (!result.loading && result.data?.refTest?.__typename !== 'RefTest')) {
              throw new Error('Ref Test not found');
            }
          }),
          catchError(() => {
            this.clearDetail();
            return of(null);
          }),
          finalize(() => {
            this._cacheUpdater.setDetailQueryLoading(id, false);
            this._cacheUpdater.replayPendingEvents();
          }),
        );
      }),
    ),
    { initialValue: null },
  );

  readonly loading = computed(() => {
    const accepted = this._accepted();
    if (!accepted || accepted.variables !== this._variables() ||
      accepted.revision !== this._cacheUpdater.revision()) return true;
    const refTest = this._queryResult()?.data?.refTest;
    return refTest?.__typename !== 'RefTest' || refTest.id !== this._refTestId();
  });
  readonly refTestData = computed(() => {
    return (this.loading() ? undefined : this._queryResult()?.data?.refTest) as RefTest;
  });

  /* ------------------------------------------------------------------------ */
  /* Setters                                                                 */
  /* ------------------------------------------------------------------------ */

  setRefTestId(id: string): void {
    this._refTestId.set(id);
  }

  clearDetail(): void {
    this._refTestId.set('');
    this._cacheUpdater.clearSchedules();
    void this._router.navigate(['/ref-tests']);
  }

  refreshSchedules(): void {
    if (this._refTestId()) this._cacheUpdater.invalidateSchedules();
  }

  refreshDetail(): void {
    if (this._refTestId()) this._cacheUpdater.refreshActiveDetail();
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

  sendInvitations(
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<string[]> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    return runMutation(
      this._sendInvitationsGQL.mutate({ variables: { input: { ids: [this._refTestId()] } } }),
      destroyRef,
      callbacks,
      (r) => r.data?.sendInvitations?.sendInvitationsResult?.sentRefTests.map((s) => s.id) ?? [],
    );
  }

  sendResults(
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<string[]> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    return runMutation(
      this._sendResultsGQL.mutate({ variables: { input: { ids: [this._refTestId()] } } }),
      destroyRef,
      callbacks,
      (r) => r.data?.sendResults?.sendResultsResult?.sentRefTests.map((s) => s.id) ?? [],
    );
  }

  resetRefTests(
    input: Omit<ResetRefTestsInput, 'ids'>,
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<{ successCount: number; failedCount: number }> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    const ids = [this._refTestId()];
    return runMutation(
      this._resetRefTestsGQL.mutate({
        variables: { input: { ...input, ids }, includeResults: this._cacheUpdater.canViewResults() },
        fetchPolicy: 'no-cache',
        update: (_, { data }) => {
          if (data?.resetRefTests?.resetRefTestsResult?.successfullyReset) this._cacheUpdater.invalidateResults();
        },
      }),
      destroyRef,
      callbacks,
      (r) => {
        const res = r.data?.resetRefTests?.resetRefTestsResult;
        // A per-item refusal is a failed single command. Keep the dialog and its draft open.
        if (!res?.successfullyReset) throw new Error(res?.errors[0]?.errorCode ?? 'REFTEST_FAILED');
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
    const ids = [this._refTestId()];
    const transition = this._cacheUpdater.beginTransition('RefTestRevived', ids);
    return runMutation(
      this._reviveRefTestsGQL.mutate({
        variables: { input: { ...input, ids } },
        update: (_, { data }) =>
          transition.confirm(data?.reviveRefTests?.reviveRefTestsResult?.revivedRefTests),
      }),
      destroyRef,
      transition.cancelOnError(callbacks),
      (r) => {
        const res = r.data?.reviveRefTests?.reviveRefTestsResult;
        if (!res?.successfullyRevived) throw new Error(res?.errors[0]?.errorCode ?? 'REFTEST_FAILED');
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
    callbacks: MutationCallbacks<void> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    return runMutation(
      this._updateRefTestDetailsGQL.mutate({
        variables: {
          input: {
            id: this._refTestId(),
            firstName: input.firstName,
            lastName: input.lastName,
            email: input.email,
          },
        },
      }),
      destroyRef,
      callbacks,
      (r) => this.afterEdit(r.data?.updateRefTestDetails.refTest),
    );
  }

  updateRefTestConfiguration(
    input: UpdateRefTestConfigurationInput,
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<void> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    return runMutation(
      this._updateRefTestConfigurationGQL.mutate({ variables: { input } }),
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
    return runMutation(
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
    return runMutation(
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
    return runMutation(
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
    return toObservable(this._variables).pipe(
      switchMap(({ id }) =>
        !id ? EMPTY : this._refTestUpdatedGQL.subscribe({ variables: { id }, fetchPolicy: 'no-cache' }).pipe(
          tap((result) => {
            const event = result.data?.refTestUpdated;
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
              this._errorReporter.report('ref-test-detail.subscription.unknown-event', event);
              return;
            }

            if (event.__typename === 'RefTestDeleted') {
              void this._router.navigate(['/ref-tests']);
            } else if (event.__typename !== 'RefTestResultSent' && !invalidatesResult(event.__typename)) {
              // Reconcile the cache transition first. Its event omits the version, dates and
              // schedule permissions that may have changed alongside the visible status.
              this.refreshDetail();
            }
          }),
          catchError(() => EMPTY),
        ),
      ),
      takeUntilDestroyed(destroyRef),
    );
  }
}
