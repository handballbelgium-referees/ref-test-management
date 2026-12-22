import { computed, DestroyRef, inject, Service, Signal, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import { Router } from '@angular/router';
import { Apollo, QueryRef } from 'apollo-angular';
import { catchError, EMPTY, finalize, Observable, switchMap, tap } from 'rxjs';
import {
  ExtendRefTestTimeGQL,
  ExtendRefTestTimeInput,
  GetRefTestByIdGQL,
  GetRefTestByIdQuery,
  GetRefTestByIdQueryVariables,
  RefTestResetType,
  RefTestUpdatedGQL,
  RefTestUpdatedSubscription,
  RegenerateRefTestTokenGQL,
  RegenerateRefTestTokenInput,
  ResetRefTestsGQL,
  ReviveRefTestsGQL,
  SendRefTestInvitationsGQL,
  SendRefTestResultsGQL,
  UpdateRefTestConfigurationGQL,
  UpdateRefTestConfigurationInput,
  UpdateRefTestDetailsGQL,
  UpdateRefTestDetailsInput,
  UpdateRefTestNotificationSettingsGQL,
  UpdateRefTestNotificationSettingsInput,
} from '../../../../../graphql/generated';
import { OrganizerSession } from '../../../auth/services/organizer-session';
import { Permissions } from '../../../auth/models/permissions';
import { PermissionsService } from '../../../auth/services/permissions';
import { ErrorReporter } from '../../../services/error-reporter';
import { MutationCallbacks, runMutation } from '../../../shared/utils/apollo-utils';
import { QueueOutcome, deliveryOutstanding, queueOutcome } from '../../services/ref-test-data';
import { RefTestCacheUpdater } from '../../services/ref-test-cache-updater';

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

  private readonly _queryResult = toSignal(
    toObservable(this._refTestId).pipe(
      switchMap((id) => {
        if (!id) return EMPTY;

        const ref = this._getRefTestByIdGQL.watch({
          variables: {
            id,
            skipQuestions: !this._permissions.hasPermission(
              Permissions.RefTests.ViewDetailQuestions,
            ),
          },
        });
        this._queryRef = ref;
        this._cacheUpdater.setDetailQueryLoading(id, ref.getCurrentResult().loading);
        return ref.valueChanges.pipe(
          tap(({ loading, data }) => {
            if (loading) return;
            if (data?.refTest?.__typename === 'RefTest' && deliveryOutstanding(data.refTest.delivery)) {
              ref.startPolling(10000);
            } else {
              ref.stopPolling?.();
            }
          }),
          tap((result) => this._cacheUpdater.setDetailQueryLoading(id, result.loading)),
          finalize(() => {
            this._cacheUpdater.setDetailQueryLoading(id, false);
            this._cacheUpdater.replayPendingEvents();
          }),
        );
      }),
      tap((result) => {
        this._cacheUpdater.replayPendingEvents();
        if (result.data?.refTest?.__typename === 'RefTest') {
          return;
        }
        if (result.data?.refTest?.__typename === 'RefTestNotFoundError') {
          throw new Error('Ref Test not found');
        }
      }),
      catchError(() => {
        this._router.navigate(['/ref-tests']);
        return EMPTY;
      }),
    ),
    { initialValue: null },
  );

  // A fresh organizer view has no result until its component-scoped query starts.
  readonly loading = computed(() => this._queryResult()?.loading ?? true);
  readonly refTestData = computed(() => {
    const refTest = this._queryResult()?.data?.refTest;
    if (!this.loading() && refTest?.__typename !== 'RefTest') {
      throw new Error('Ref Test not found');
    }
    return refTest as RefTest;
  });

  /* ------------------------------------------------------------------------ */
  /* Setters                                                                 */
  /* ------------------------------------------------------------------------ */

  constructor() {
    inject(OrganizerSession).suspensionChanges.pipe(takeUntilDestroyed()).subscribe(paused => {
      if (paused) this._queryRef?.stopPolling();
      else void this._queryRef?.refetch().catch(error =>
        this._errorReporter.report('ref-test-detail.resume', error));
    });
  }

  setRefTestId(id: string): void {
    this._refTestId.set(id);
  }

  /* ------------------------------------------------------------------------ */
  /* Mutations (Public API)                                                   */
  /* ------------------------------------------------------------------------ */

  sendInvitations(
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<QueueOutcome> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    return runMutation(
      this._sendInvitationsGQL.mutate({ refetchQueries: ['GetRefTests', 'GetRefTestById'], variables: { input: { ids: [this._refTestId()] } } }),
      destroyRef,
      callbacks,
      (r) => queueOutcome(r.data?.sendInvitations?.sendInvitationsResult),
    );
  }

  sendResults(
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<QueueOutcome> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    return runMutation(
      this._sendResultsGQL.mutate({ refetchQueries: ['GetRefTests', 'GetRefTestById'], variables: { input: { ids: [this._refTestId()] } } }),
      destroyRef,
      callbacks,
      (r) => queueOutcome(r.data?.sendResults?.sendResultsResult),
    );
  }

  resetRefTests(
    input: {
      resetType: RefTestResetType;
      regenerateToken: boolean;
    },
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<{ successCount: number; failedCount: number }> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    const ids = [this._refTestId()];
    const transition = this._cacheUpdater.beginTransition('RefTestReset', ids);
    return runMutation(
      this._resetRefTestsGQL.mutate({
        variables: {
          input: {
            ids,
            resetType: input.resetType,
            regenerateToken: input.regenerateToken,
          },
        },
        update: (_, { data }) =>
          transition.confirm(data?.resetRefTests?.resetRefTestsResult?.resetRefTests),
      }),
      destroyRef,
      transition.cancelOnError(callbacks),
      (r) => {
        const res = r.data?.resetRefTests?.resetRefTestsResult;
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
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    const ids = [this._refTestId()];
    const transition = this._cacheUpdater.beginTransition('RefTestRevived', ids);
    return runMutation(
      this._reviveRefTestsGQL.mutate({
        variables: { input: { ids } },
        update: (_, { data }) =>
          transition.confirm(data?.reviveRefTests?.reviveRefTestsResult?.revivedRefTests),
      }),
      destroyRef,
      transition.cancelOnError(callbacks),
      (r) => {
        const res = r.data?.reviveRefTests?.reviveRefTestsResult;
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
            resendInvitation: input.resendInvitation,
          },
        },
      }),
      destroyRef,
      callbacks,
      (r) => {
        if (!r.data?.updateRefTestDetails?.refTest) throw new Error('updateRefTestDetails failed');
        // A recipient correction can revoke the previous invitation.
        void this._queryRef?.refetch();
      },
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
      (r) => {
        if (!r.data?.updateRefTestConfiguration?.refTest) throw new Error('updateRefTestConfiguration failed');
      },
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
      (r) => {
        if (!r.data?.updateRefTestNotificationSettings?.refTest) throw new Error('Change rejected');
        void this._queryRef?.refetch();
      },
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
      (r) => {
        const res = r.data?.extendRefTestTime.refTest;
        return res;
      },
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
      (r) => {
        if (!r.data?.regenerateRefTestToken?.refTest) throw new Error('Change rejected');
        void this._queryRef?.refetch();
      },
    );
  }

  /* ------------------------------------------------------------------------ */
  /* Subscription + Cache Updates                                             */
  /* ------------------------------------------------------------------------ */

  public subscribeToRefTestUpdates(
    destroyRef: DestroyRef,
  ): Observable<Apollo.SubscribeResult<RefTestUpdatedSubscription>> {
    return toObservable(this._refTestId).pipe(
      switchMap((id) =>
        this._refTestUpdatedGQL.subscribe({ variables: { id } }).pipe(
          tap((result) => {
            const event = result.data?.refTestUpdated;
            if (!event) return;

            if (this._refTestId() !== event.id) return;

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

            if (event.__typename === 'RefTestDeleted') this._router.navigate(['/ref-tests']);
          }),
          catchError(() => EMPTY),
          takeUntilDestroyed(destroyRef),
        ),
      ),
    );
  }
}
