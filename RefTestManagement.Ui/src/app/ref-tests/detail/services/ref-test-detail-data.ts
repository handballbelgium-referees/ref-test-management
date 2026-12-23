import { configurationAvailable, notificationChanges, notificationFields } from './edit-eligibility';
import { PendingDetailEdits } from './pending-detail-edits';
import { Dialog } from '../../../shared/components/dialog/dialog';
import { afterNextRender, computed, DestroyRef, DOCUMENT, inject, Injector, Service, Signal, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import { Router } from '@angular/router';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { Apollo, QueryRef } from 'apollo-angular';
import { catchError, EMPTY, finalize, map, merge, Observable, of, scan, startWith, Subject, switchMap, tap, timeout } from 'rxjs';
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
import { TranslateService } from '@ngx-translate/core';
import { Banner } from '../../../services/banner';
import { ErrorReporter } from '../../../services/error-reporter';
import { MutationCallbacks, runMutation } from '../../../shared/utils/apollo-utils';
import { QueueOutcome, deliveryOutstanding, queueOutcome } from '../../services/ref-test-data';
import { RefTestCacheUpdater } from '../../services/ref-test-cache-updater';
import { completeEdit, completeParticipant } from './participant-visibility';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

export function questionFailure(error: unknown): 'temporary' | 'verify' | undefined {
  if (!CombinedGraphQLErrors.is(error) || !error.errors.length) return;
  let verify = false;
  for (const issue of error.errors) {
    if (issue.path?.length !== 2 || issue.path[0] !== 'refTest' || issue.path[1] !== 'questions') return;
    const code = issue.extensions?.['code'];
    if (code === 'QUESTIONS_UNAVAILABLE') continue;
    if (code !== undefined) return;
    verify = true;
  }
  return verify ? 'verify' : 'temporary';
}

function accessDenied(error: unknown): boolean {
  const failure = error as { status?: number; statusCode?: number } | undefined;
  const status = failure?.status ?? failure?.statusCode;
  return status === 401 || status === 403 || (CombinedGraphQLErrors.is(error) && error.errors.some(issue =>
    ['UNAUTHENTICATED', 'FORBIDDEN', 'AUTH_NOT_AUTHORIZED'].some(code => code === issue.extensions?.['code'])));
}

interface DetailState {
  record?: RefTest;
  refreshing: boolean;
  retry: boolean;
}

const initial: DetailState = { refreshing: false, retry: false };

/** Retain a record only inside its own watch, and only through a transient refresh. */
export function detailState(previous: DetailState, result: {
  loading: boolean;
  data?: GetRefTestByIdQuery;
  error?: unknown;
  incomplete?: boolean;
}): DetailState {
  const record = result.data?.refTest;
  if (record?.__typename === 'RefTestNotFoundError') return initial;
  if (result.loading) return { ...previous, refreshing: true, retry: false };
  if (result.incomplete && previous.record && !result.error) return { ...previous, refreshing: false, retry: true };
  if (result.error) {
    const failure = result.error as { status?: number; statusCode?: number };
    const status = failure.status ?? failure.statusCode;
    if (previous.record && (result.error instanceof TypeError || status === 0 || status === 408 || status === 429 || (status && status >= 500))) {
      return { ...previous, refreshing: false, retry: true };
    }
    return initial;
  }
  return record?.__typename === 'RefTest' ? { ...initial, record } : initial;
}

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

  readonly editing = signal(false);
  // The detail route outlives its Details and Questions tabs.
  private readonly destroyRef = inject(DestroyRef);
  private readonly document = inject(DOCUMENT);
  private readonly injector = inject(Injector);
  private readonly readReady = signal(false);
  private readonly edits = inject(PendingDetailEdits);
  readonly uncertain = computed(() => this.edits.current(this.refTestId())?.phase === 'unknown');
  readonly participantConcealed = computed(() => this._cacheUpdater.retirement.isConcealed(this.refTestId()));
  readonly editorReady = computed(() => this.readReady() && !this.participantConcealed() && !this.edits.current(this.refTestId()));
  readonly participantGrantChecking = computed(() => this._permissions.permissions() === undefined);
  readonly participantAllowed = computed(() => {
    const record = this.refTestData();
    return !!record && this._permissions.hasPermission(Permissions.RefTests.UpdateDetails) &&
      completeParticipant(record, this.refTestId()) &&
      record.status !== 'IN_PROGRESS' && record.status !== 'COMPLETED';
  });
  readonly participantEditable = computed(() =>
    this.participantAllowed() && !this.refreshing() && !this.refreshFailed());
  readonly participantReady = computed(() => this.participantEditable() && this.editing() && this.editorReady());

  private readonly afterWrite = new Subject<boolean>();
  private readonly editingChanges = merge(toObservable(this.editing), this.afterWrite);
  private readonly banner = inject(Banner);
  private readonly translate = inject(TranslateService);
  private _queryRef?: QueryRef<GetRefTestByIdQuery, GetRefTestByIdQueryVariables>;

  private activeRecordId?: string;
  readonly verifyingAccess = signal(false);
  // A core-only read can revoke eligibility, but cannot provide a new edit baseline.
  private readonly coreState = signal<Pick<RefTest, 'id' | 'status' | 'invitationSent' | 'resultsSent'> | undefined>(undefined);
  readonly eligibility = computed(() => {
    const core = this.coreState();
    return core && core.id === this.refTestId() ? core : this.refTestData();
  });

  private readonly _queryResult = toSignal(
    toObservable(this._refTestId).pipe(
      switchMap((id) => {
        if (!id) return of(initial);

        return this.editingChanges.pipe(
          switchMap(editing => {
            const outcome = this.edits.current(id);
            this.readReady.set(false);
            const skipQuestions = !this._permissions.hasPermission(Permissions.RefTests.ViewDetailQuestions);
            const ref = this._getRefTestByIdGQL.watch({
              // A list response must never pair its fields with another read's edit revision.
              fetchPolicy: editing ? 'no-cache' : 'network-only',
              variables: { id, skipQuestions },
              context: { editingDetail: editing, queryDeduplication: false },
            });
            this._queryRef = ref;
            this._cacheUpdater.setDetailQueryLoading(id, ref.getCurrentResult().loading);
            return ref.valueChanges.pipe(
              map(({ loading, data, dataState, error }) => {
                const projection = data?.refTest;
                // The session link and switchMap cancel obsolete requests. Only a settled,
                // current network result can retire an editor, even if edit fields are absent.
                const current = !loading && !error && id === this._refTestId() && ref === this._queryRef;
                if (current && projection?.__typename === 'RefTestNotFoundError') {
                  this._cacheUpdater.confirmMissing(id);
                  return { loading, error, incomplete: false, data: undefined };
                }
                if (current && editing && projection?.__typename === 'RefTest' && projection.id === id &&
                    this._cacheUpdater.retirement.completeRedaction(projection)) {
                  this._cacheUpdater.retirement.observe(projection);
                  return { loading, error, incomplete: false, data: undefined };
                }
                if (dataState === 'partial') return { loading, error, incomplete: true, data: undefined };
                const record = data?.refTest;
                if (editing && record?.__typename === 'RefTest' &&
                    (record.id !== id || !completeEdit(record, skipQuestions) || !completeParticipant(record, id))) {
                  return { loading, error, incomplete: true, data: undefined };
                }
                if (current && record?.__typename === 'RefTest' && record.id === id) {
                  this.coreState.set(undefined);
                  if (record.isAnonymized === false) {
                    this.activeRecordId = id;
                    if (editing && dataState === 'complete') this.edits.reconcile(id, outcome, record.editRevision);
                  }
                }
                const visible = record?.__typename !== 'RefTest' ||
                  (record.id === id && this._cacheUpdater.retirement.visible(record));
                return { loading, error, incomplete: false, data: visible ? data : undefined };
              }),
              switchMap(result => {
                if (!result.loading && this.participantConcealed()) {
                  if (accessDenied(result.error)) {
                    this.readReady.set(false);
                    void this._router.navigate(['/ref-tests']);
                    return of({ loading: false, incomplete: false, data: undefined, error: undefined });
                  }
                  return of({ loading: false, incomplete: true, data: undefined, error: undefined });
                }
                const failure = questionFailure(result.error);
                // Dismissing an unavailable editor starts a normal detail read.
                // Keep verifying access if its question field is still unavailable.
                if (result.loading || !failure || (!editing && this.coreState()?.id !== id) || skipQuestions ||
                    this.activeRecordId !== id || this._refTestId() !== id) return of(result);

                // Never promote partial results to an edit baseline. Older servers lack
                // the service-specific code, so confirm access without the failing field.
                const retry = { loading: false, incomplete: true, data: undefined, error: undefined };
                const partial = CombinedGraphQLErrors.is(result.error)
                  ? (result.error.data as GetRefTestByIdQuery | null)?.refTest : undefined;
                if (partial?.__typename === 'RefTestNotFoundError') {
                  this._cacheUpdater.confirmMissing(id);
                  return of(result);
                }
                if (partial?.__typename === 'RefTest' && partial.id === id &&
                    this._cacheUpdater.retirement.completeRedaction(partial)) {
                  this._cacheUpdater.retirement.observe(partial);
                  return of(result);
                }
                if (failure === 'temporary' && !partial) return of(retry);
                this.readReady.set(false);
                const host = this.document.activeElement?.closest<HTMLElement>('app-ref-test-detail');
                const tab = host?.querySelector<HTMLElement>('nav a[aria-current="page"]:focus');
                const restore = tab ? () => {
                  if (tab.isConnected && !tab.closest('[hidden], [inert]')) tab.focus();
                } : host && Dialog.captureFocus(host);
                this.verifyingAccess.set(true);
                return this._getRefTestByIdGQL.fetch({
                  variables: { id, skipQuestions: true },
                  fetchPolicy: 'no-cache',
                  context: { queryDeduplication: false, participantCoreRead: true },
                }).pipe(
                  timeout(10000),
                  map(({ data, error }) => {
                    const core = data?.refTest;
                    if (error || id !== this._refTestId()) return result;
                    if (core?.__typename === 'RefTestNotFoundError') this._cacheUpdater.confirmMissing(id);
                    if (core?.__typename !== 'RefTest' || core.id !== id) return result;
                    this._cacheUpdater.retirement.observe(core);
                    if (!completeEdit(core, true)) return result;
                    if (core.isAnonymized === false) {
                      const { status, invitationSent, resultsSent } = core;
                      this.coreState.set({ id, status, invitationSent, resultsSent });
                    }
                    return !core.isAnonymized && !this._cacheUpdater.retirement.has(id) ? retry : result;
                  }),
                  catchError(() => of(result)),
                  startWith({ ...retry, loading: true }),
                  finalize(() => {
                    this.verifyingAccess.set(false);
                    if (restore && !this.destroyRef.destroyed) {
                      afterNextRender(() => {
                        if (this._refTestId() === id && this.document.activeElement === this.document.body) restore();
                      }, { injector: this.injector });
                    }
                  }),
                );
              }),
              tap(({ loading, data, error }) => {
                this.readReady.set(editing && !loading && !error && data?.refTest?.__typename === 'RefTest');
                if (loading) return;
                if (error && !data) this.banner.error(this.translate.instant('ref_tests.list.query_error'));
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
          scan(detailState, initial),
        );
      }),
      tap((state) => {
        this._cacheUpdater.replayPendingEvents();
        if (this._refTestId() && !this.participantConcealed() && !state.refreshing && !state.record) void this._router.navigate(['/ref-tests']);
      }),
      catchError(() => {
        void this._router.navigate(['/ref-tests']);
        return of(initial);
      }),
    ),
    { initialValue: initial },
  );

  // A new route must not inherit the previous watch while toObservable switches IDs.
  readonly loading = computed(() => !this.refTestData());
  readonly refTestData = computed(() => {
    const record = this._queryResult().record;
    return (record?.id === this._refTestId() && this._cacheUpdater.retirement.visible(record)
      ? record : undefined) as RefTest;
  });
  readonly refreshing = computed(() => this._queryResult().refreshing);
  readonly refreshFailed = computed(() => this._queryResult().retry);

  constructor() {
    this.edits.settled.pipe(takeUntilDestroyed()).subscribe(id => {
      if (this.refTestId() === id) this.reconcileWrite();
    });
    this._cacheUpdater.retirement.retired.pipe(takeUntilDestroyed()).subscribe(id => {
      // A first visit to an already redacted projection has no live draft to retire.
      if (id !== this._refTestId()) return;
      if (this.activeRecordId !== id && this._cacheUpdater.retirement.isAnonymized(id)) return;
      this.activeRecordId = undefined;
      this.readReady.set(false);
      this.coreState.set(undefined);
      this._refTestId.set('');
      this._queryRef?.stopPolling?.();
      this._queryRef = undefined;
      void this._router.navigate(['/ref-tests'], { state: { retired: true } });
    });
    inject(OrganizerSession).suspensionChanges.pipe(takeUntilDestroyed()).subscribe(paused => {
      if (paused) this._queryRef?.stopPolling();
      else this.refresh();
    });
  }

  // A refetch can coalesce with an older read. Detach it and start a new watch
  // so only a response requested after the mutation can advance the draft.
  reconcileWrite(): void {
    this.afterWrite.next(this.editing());
  }

  private retrying?: QueryRef<GetRefTestByIdQuery, GetRefTestByIdQueryVariables>;

  retryEditRead(): void {
    const ref = this._queryRef;
    if (!ref || this.retrying === ref || this.refreshing() || (!this.refreshFailed() && !this.uncertain())) return;
    this.retrying = ref;
    this.readReady.set(false);
    void ref.refetch().catch(error => this._errorReporter.report('ref-test-detail.retry', error))
      .finally(() => {
        if (this.retrying === ref) this.retrying = undefined;
      });
  }

  retryParticipantRead(): void {
    if (!this.participantConcealed() || this.refreshing() || !this._queryRef || this.retrying === this._queryRef) return;
    const ref = this._queryRef;
    this.retrying = ref;
    this.readReady.set(false);
    void ref.refetch().catch(error => this._errorReporter.report('ref-test-detail.retry', error))
      .finally(() => {
        if (this.retrying === ref) this.retrying = undefined;
      });
  }

  refresh(): void {
    this.readReady.set(false);
    void this._queryRef?.refetch().catch(error =>
      this._errorReporter.report('ref-test-detail.resume', error));
  }

  /* ------------------------------------------------------------------------ */
  /* Setters                                                                 */
  /* ------------------------------------------------------------------------ */

  setRefTestId(id: string): void {
    if (id !== this._refTestId()) {
      this.activeRecordId = undefined;
      this.coreState.set(undefined);
    }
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
  ): { loading: Signal<boolean>; success: Signal<boolean> } | void {
    if (!this.participantReady() || input.id !== this.refTestId() ||
        !input.expectedRevision || input.expectedRevision !== this.refTestData()?.editRevision) {
      return;
    }
    return runMutation(
      this._updateRefTestDetailsGQL.mutate({
        // The confirmation lacks retirement state. Refresh the full record instead.
        fetchPolicy: 'no-cache',
        variables: {
          input: {
            id: input.id,
            expectedRevision: input.expectedRevision,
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
    callbacks: MutationCallbacks<void> = {},
  ) {
    const id = this.refTestId();
    const revision = input.expectedRevision;
    if (!this.editorReady() || input.id !== id || !revision || revision !== this.refTestData()?.editRevision) return;
    if (!configurationAvailable(this.eligibility())) return;
    return this.edits.run(id, revision,
      () => this._updateRefTestConfigurationGQL.mutate({
        fetchPolicy: 'no-cache', refetchQueries: ['GetRefTests'], variables: { input },
      }),
      'updateRefTestConfiguration',
      callbacks,
    );
  }

  updateRefTestNotificationSettings(
    input: UpdateRefTestNotificationSettingsInput,
    callbacks: MutationCallbacks<void> = {},
  ) {
    const id = this.refTestId();
    const revision = input.expectedRevision;
    const current = this.refTestData();
    if (!current || current.id !== id || input.id !== id || !revision || revision !== current.editRevision ||
        !this.editing() || !this.editorReady() || this.eligibility() !== current ||
        !this._permissions.hasPermission(Permissions.RefTests.UpdateNotifications) ||
        current.delivery?.invitation === 'processing' || current.delivery?.result === 'processing') return;
    const changes = notificationChanges(current, input, notificationFields(current));
    if (!changes) return;
    return this.edits.run(id, revision,
      () => this._updateRefTestNotificationSettingsGQL.mutate({
        fetchPolicy: 'no-cache', refetchQueries: ['GetRefTests'],
        variables: { input: { id, expectedRevision: revision, ...changes } },
      }),
      'updateRefTestNotificationSettings',
      callbacks,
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
      switchMap((id) => !id ? EMPTY :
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
            if (handled && this.editing() && this._refTestId() === id) this.refresh();
            if (!handled) {
              this._errorReporter.report('ref-test-detail.subscription.unknown-event', event);
              return;
            }
          }),
          catchError(() => EMPTY),
          takeUntilDestroyed(destroyRef),
        ),
      ),
    );
  }
}
