import { computed, DestroyRef, DOCUMENT, effect, ErrorHandler, inject, Service, Signal, signal, untracked } from '@angular/core';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import { ApolloClient } from '@apollo/client';
import { Apollo } from 'apollo-angular';
import {
  catchError,
  combineLatest,
  concat,
  defer,
  distinctUntilChanged,
  EMPTY,
  filter,
  ignoreElements,
  map,
  Observable,
  of,
  startWith,
  Subject,
  switchMap,
  tap,
  timer,
} from 'rxjs';
import {
  ApproveRefTestsGQL,
  DeleteRefTestsGQL,
  GetRefTestsAllCountsGQL,
  GetRefTestsGQL,
  GetRefTestsQuery,
  RefTestResetType,
  RefTestsUpdatedGQL,
  RejectRefTestsGQL,
  ResetRefTestsGQL,
  ReviveRefTestsGQL,
  SendRefTestInvitationsGQL,
  SendRefTestResultsGQL,
  SendReportGQL,
} from '../../../../graphql/generated';
import { MutationCallbacks, runMutation } from '../../shared/utils/apollo-utils';
import { Permissions } from '../../auth/models/permissions';
import { PermissionsService } from '../../auth/services/permissions';
import { FeatureCapabilities, ReportFormat } from '../../services/feature-capabilities';
import { REF_TEST_CONFIG } from '../list/services/constants';
import { RefTestQueryBuilder } from '../list/services/ref-test-query-builder';
import { IRefTestFilter, IReportResult } from '../list/services/types';
import { RefTestCacheUpdater } from './ref-test-cache-updater';
import { hasResultFields } from './ref-test-cache-planner';

type BatchOutcome = { successCount: number; failedCount: number; errorCode?: string; failedIds?: string[] };

// Error records carry database UUIDs. Selection and successful nodes use Relay IDs.
function failedSelection(ids: string[], successes?: readonly { id: string }[]): string[] {
  const completed = new Set(successes?.map(row => row.id));
  return ids.filter(id => !completed.has(id));
}

function failureCode(errors?: readonly { errorCode: string }[]): string | undefined {
  // Surface actionable refusals even if another row failed first.
  return ['REFTEST_ALREADY_PUBLISHED', 'REFTEST_REOPEN_SINGLE', 'REFTEST_REOPEN_REQUIRED',
    'REFTEST_WINDOW_CLOSED', 'REFTEST_RESULT_HELD'].find(code => errors?.some(row => row.errorCode === code))
    ?? errors?.[0]?.errorCode;
}

/** Only translate known refusals. Unknown failures retain their operation-specific handling. */
export function featureErrorKey(error: unknown): string | undefined {
  const message = (code: unknown) => {
    if (code === 'REPORT_FORMATS_STALE') return 'featureAccess.reportChanged';
    if (code === 'FEATURE_DISABLED' || code === 'SETTINGS_UNAVAILABLE') return 'featureAccess.unavailable';
    return undefined;
  };
  if (!error || typeof error !== 'object') return message(error);
  const failure = error as {
    errorCode?: string; message?: string;
    errors?: { extensions?: { code?: string }; errorCode?: string }[];
  };
  return message(failure.errorCode) ?? message(failure.message) ??
    (Array.isArray(failure.errors)
      ? failure.errors.map(item => message(item?.extensions?.code ?? item?.errorCode)).find(Boolean)
      : undefined);
}

export function refTestAccessDenied(error: unknown): boolean {
  if (error instanceof Error && error.message === 'REFTEST_FORBIDDEN') return true;
  if (!error || typeof error !== 'object') return false;
  const failure = error as {
    status?: number;
    statusCode?: number;
    errors?: { extensions?: { code?: string } }[];
  };
  return [401, 403].includes(failure.statusCode ?? failure.status ?? 0)
    || !!failure.errors?.some(({ extensions }) =>
      !!extensions?.code?.startsWith('AUTH_') || ['FORBIDDEN', 'REFTEST_FORBIDDEN'].includes(extensions?.code ?? ''));
}

/* -------------------------------------------------------------------------- */
/* Service                                                                    */
/* -------------------------------------------------------------------------- */

/** Facade for RefTest list state, queries, pagination, and mutations. */
@Service()
export class RefTestData {
  private readonly _apollo = inject(Apollo);
  private readonly _errorHandler = inject(ErrorHandler);
  private readonly _getRefTestsGQL = inject(GetRefTestsGQL);
  private readonly _cacheUpdater = inject(RefTestCacheUpdater);
  private readonly _getRefTestsAllCountsGQL = inject(GetRefTestsAllCountsGQL);
  private readonly _deleteRefTestsGQL = inject(DeleteRefTestsGQL);
  private readonly _sendInvitationsGQL = inject(SendRefTestInvitationsGQL);
  private readonly _sendResultsGQL = inject(SendRefTestResultsGQL);
  private readonly _sendReportGQL = inject(SendReportGQL);
  private readonly _resetRefTestsGQL = inject(ResetRefTestsGQL);
  private readonly _reviveRefTestsGQL = inject(ReviveRefTestsGQL);
  private readonly _approveRefTestsGQL = inject(ApproveRefTestsGQL);
  private readonly _rejectRefTestsGQL = inject(RejectRefTestsGQL);
  private readonly _refTestsUpdatedGQL = inject(RefTestsUpdatedGQL);
  private readonly _queryBuilder = inject(RefTestQueryBuilder);
  private readonly _destroyRef = inject(DestroyRef);
  private readonly _queryError = signal<unknown | null>(null);
  private readonly _queryLoading = signal(true);
  private readonly _queryRefresh = new Subject<void>();
  private _revalidateOnEntry = false;
  private readonly _permissions = inject(PermissionsService);
  private readonly _document = inject(DOCUMENT);
  private readonly _features = inject(FeatureCapabilities);
  private readonly _live = computed(() => this._features.has('StaffLiveUpdates'));
  private readonly _live$ = toObservable(this._live);
  private readonly _manualUpdates = signal(false);
  readonly manualUpdates = this._manualUpdates.asReadonly();
  private readonly _canView = computed(() => this._permissions.hasPermission(Permissions.RefTests.ViewList));
  readonly canViewResults = this._cacheUpdater.canViewResults;
  private readonly _access = computed(() => !this._canView() ? 'none' : this.canViewResults() ? 'results' : 'list');
  private readonly _access$ = toObservable(this._access);
  private readonly _filter = this._cacheUpdater.listFilter;
  private readonly _accessDenied = signal(false);
  readonly accessLost = computed(() => !this._canView() || this._accessDenied());

  /* ------------------------------------------------------------------------ */
  /* Queries                                                                  */
  /* ------------------------------------------------------------------------ */

  private listVariables(filter: IRefTestFilter) {
    return {
      first: filter.pagingInfo.first,
      after: filter.pagingInfo.after,
      where: this._queryBuilder.buildWhereFilter(filter),
      order: this._queryBuilder.buildOrderClause(filter),
      includeResults: this.canViewResults(),
    };
  }

  private readonly _queryRef = this._getRefTestsGQL.watch({
    variables: this.listVariables(this._filter()),
    context: { queryDeduplication: false },
    fetchPolicy: 'network-only',
    notifyOnNetworkStatusChange: true,
  });

  private readonly _countsQueryRef = this._getRefTestsAllCountsGQL.watch({
    variables: this._cacheUpdater.buildCountsVariables(),
    notifyOnNetworkStatusChange: true,
  });
  private readonly _lastQueryData = signal<{
    data: GetRefTestsQuery;
    revision: number;
    includeResults: boolean;
  } | undefined>(undefined);
  private _activeFilter = this._filter();

  constructor() {
    let previous = this._access();
    effect(() => {
      const access = this._access();
      if (access === 'none' || access !== previous) {
        this.clearList();
        // The list and detail share rows, but their grants can change independently.
        untracked(() => this._cacheUpdater.refreshActiveDetail());
      }
      previous = access;
    });
    this._cacheUpdater.refreshRequests
      .pipe(takeUntilDestroyed(this._destroyRef))
      .subscribe((refresh) => this.refreshActiveQueries(refresh));
  }

  private clearList(): void {
    this._lastQueryData.set(undefined);
    this._cacheUpdater.setListQueryLoading(false);
    this._cacheUpdater.setCountsQueryLoading(false);
    this._cacheUpdater.clearSchedules();
  }

  private handleAccessError(error: unknown): void {
    if (!refTestAccessDenied(error)) return;
    this._accessDenied.set(true);
    this.clearList();
  }

  private failListRead(error: unknown): void {
    if (refTestAccessDenied(error)) this._accessDenied.set(true);
    this.clearList();
    this._queryError.set(error);
    this._queryLoading.set(false);
  }

  refreshSchedules(): void {
    if (this._canView()) this._cacheUpdater.invalidateSchedules();
  }

  private readonly _queryResult = toSignal(
    combineLatest([
      toObservable(this._filter),
      this._queryRefresh.pipe(startWith(undefined)),
      this._access$,
    ]).pipe(
      switchMap(([filter, , access]) => {
        if (access === 'none' || access !== this._access() || filter !== this._filter()) return of(undefined);
        if (this._activeFilter !== filter) {
          this._activeFilter = filter;
          this._lastQueryData.set(undefined);
          this._queryLoading.set(true);
        }
        this._queryRef.setVariables(this.listVariables(filter));
        return this._queryRef.valueChanges.pipe(
          tap((result) => {
            if (result.error) this.failListRead(result.error);
            if (access === this._access() && result.dataState !== 'partial' && result.data &&
              !result.error && !result.loading) {
              if (access === 'list' && hasResultFields(result.data)) {
                this.clearList();
                return;
              }
              this._accessDenied.set(false);
              this._lastQueryData.set({
                data: result.data, revision: this._cacheUpdater.readRevision(), includeResults: access === 'results',
              });
            }
            this._queryError.set(result.error ?? null);
            this._queryLoading.set(result.loading);
          }),
          tap((result) => this._cacheUpdater.setListQueryLoading(result.loading)),
          tap(() => this._cacheUpdater.replayPendingEvents()),
          catchError((error: unknown) => {
            this.failListRead(error);
            return EMPTY;
          }),
        );
      }),
    ),
  );

  readonly queryResult = computed(() => {
    if (this.accessLost()) return undefined;
    const result = this._queryResult();
    const lastData = this._lastQueryData();
    if (!result || !lastData || lastData.revision !== this._cacheUpdater.revision()
      || lastData.includeResults !== this.canViewResults()) return undefined;
    return { ...result, data: lastData.data };
  });

  readonly queryError = this._queryError.asReadonly();

  readonly loading = computed(() => !this.queryError() && this._queryLoading());

  readonly hasData = computed(() => (this.queryResult()?.data?.refTests?.edges?.length ?? 0) > 0);

  readonly hasNextPage = computed(
    () => this.queryResult()?.data?.refTests?.pageInfo?.hasNextPage ?? false,
  );

  readonly showPerformanceWarning = computed(() => {
    const loaded = this.queryResult()?.data?.refTests?.edges?.length ?? 0;
    return (
      loaded >= REF_TEST_CONFIG.PERFORMANCE_WARNING_THRESHOLD &&
      loaded < REF_TEST_CONFIG.MAX_LOADABLE_ITEMS &&
      this.hasNextPage()
    );
  });

  readonly canLoadMore = computed(() => {
    const loaded = this.queryResult()?.data?.refTests?.edges?.length ?? 0;
    return this.hasNextPage() && loaded < REF_TEST_CONFIG.MAX_LOADABLE_ITEMS;
  });

  readonly isAtMaxCapacity = computed(() => {
    const loaded = this.queryResult()?.data?.refTests?.edges?.length ?? 0;
    return loaded >= REF_TEST_CONFIG.MAX_LOADABLE_ITEMS && this.hasNextPage();
  });

  private readonly _counts = toSignal(
    combineLatest([toObservable(this._filter), this._access$]).pipe(
      switchMap(([filter, access]) => {
        if (access === 'none' || access !== this._access() || filter !== this._filter()) return of(undefined);
        this._countsQueryRef.setVariables(this._cacheUpdater.buildCountsVariables());
        return this._countsQueryRef.valueChanges.pipe(
          tap((result) => this.handleAccessError(result.error)),
          tap((result) => this._cacheUpdater.setCountsQueryLoading(result.loading)),
          tap(() => this._cacheUpdater.replayPendingEvents()),
          catchError((error: unknown) => {
            this._cacheUpdater.setCountsQueryLoading(false);
            this.handleAccessError(error);
            return of(undefined);
          }),
        );
      }),
      map((result) => result?.data),
    ),
  );

  readonly statusCounts = computed(() => {
    const data = this.accessLost() ? undefined : this._counts();
    return {
      all: data?.all?.totalCount ?? 0,
      pending: data?.pending?.totalCount ?? 0,
      inProgress: data?.inProgress?.totalCount ?? 0,
      completed: data?.completed?.totalCount ?? 0,
      expired: data?.expired?.totalCount ?? 0,
      pendingApproval: data?.pendingApproval?.totalCount ?? 0,
      rejected: data?.rejected?.totalCount ?? 0,
    };
  });

  /* ------------------------------------------------------------------------ */
  /* Pagination / Reset                                                       */
  /* ------------------------------------------------------------------------ */

  fetchMore(): Observable<ApolloClient.QueryResult<GetRefTestsQuery>> {
    if (this.accessLost()) return EMPTY;
    const revision = this._cacheUpdater.readRevision();
    const access = this._access();
    return this._cacheUpdater.trackListRead(() =>
      this._queryRef.fetchMore({
        variables: {
          ...this.listVariables(this._filter()),
          after: this.queryResult()?.data?.refTests?.pageInfo?.endCursor,
        },
      }),
    ).pipe(map(result => revision === this._cacheUpdater.revision() && access === this._access()
      ? result : { ...result, data: undefined }));
  }

  reset(): void {
    // Evict all cached refTests entries (all variable combinations / status tabs)
    // so every tab fetches fresh data on next visit.
    this._apollo.client.cache.evict({ id: 'ROOT_QUERY', fieldName: 'refTests' });
    this._apollo.client.cache.gc();
    this.refreshActiveQueries({ lists: true, counts: true });
  }

  retry(): void {
    this.refreshActiveQueries({ lists: true, counts: true });
  }

  private refreshActiveQueries(refresh: { lists: boolean; counts: boolean }): void {
    if (!this._canView()) return;
    if (refresh.lists) {
      this._queryLoading.set(true);
      // Reconnect only a failed stream. Resubscribing to a healthy watch may synchronously
      // replay the old page while the authoritative refresh is still pending.
      if (this._queryError()) this._queryRefresh.next();
      this._cacheUpdater.trackListRead(() => this._queryRef.refetch(this.listVariables(this._filter()))).subscribe({
        error: (error: unknown) => {
          this.failListRead(error);
          this._errorHandler.handleError(error);
        },
      });
    }
    if (refresh.counts) {
      this._cacheUpdater.trackCountsRead(() =>
        this._countsQueryRef.refetch(this._cacheUpdater.buildCountsVariables())).subscribe({
        error: (error: unknown) => {
          this.handleAccessError(error);
          this._errorHandler.handleError(error);
        },
      });
    }
  }

  private syncQueryLoadingState(): void {
    this._cacheUpdater.setListQueryLoading(this._queryRef.getCurrentResult().loading);
    this._cacheUpdater.setCountsQueryLoading(this._countsQueryRef.getCurrentResult().loading);
  }

  /* ------------------------------------------------------------------------ */
  /* Mutations (Public API)                                                   */
  /* ------------------------------------------------------------------------ */

  deleteRefTests(
    ids: string[],
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<string[]> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    // Register IDs before the mutation fires so the subscription handler knows to skip
    // them — whichever arrives first (SSE vs mutation response), the mutation callback
    // is the sole handler for self-initiated deletes.
    this._cacheUpdater.markPendingDeletes(ids);
    const deleteCallbacks: MutationCallbacks<string[]> = {
      ...callbacks,
      onError: (error) => {
        this._cacheUpdater.clearPendingDeletes(ids);
        callbacks.onError?.(error);
      },
      onComplete: () => {
        this._cacheUpdater.clearPendingDeletes(ids);
        callbacks.onComplete?.();
      },
    };
    return runMutation(
      this._deleteRefTestsGQL.mutate({
        variables: { input: { ids } },
        update: this._cacheUpdater.updateDeleteCache.bind(this._cacheUpdater),
      }),
      destroyRef,
      deleteCallbacks,
      (r) => r.data?.deleteRefTests?.deleteRefTestsResult?.deletedRefTests.map((d) => d.id) ?? [],
    );
  }

  sendInvitations(
    ids: string[],
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<string[]> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    return runMutation(
      this._sendInvitationsGQL.mutate({ variables: { input: { ids } }, fetchPolicy: 'no-cache' }),
      destroyRef,
      callbacks,
      (r) => {
        const result = r.data?.sendInvitations?.sendInvitationsResult;
        const denied = result?.errors?.find(row => featureErrorKey(row));
        if (denied?.errorCode && !result?.sentRefTests.length) throw new Error(denied.errorCode);
        if (result?.sentRefTests.length) this.refreshSchedules();
        return result?.sentRefTests.map(s => s.id) ?? [];
      },
    );
  }

  sendResults(
    ids: string[],
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<BatchOutcome> = {},
    requestId: string = crypto.randomUUID(),
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    return runMutation(
      this._sendResultsGQL.mutate({ variables: { input: { ids, requestId } }, fetchPolicy: 'no-cache' }),
      destroyRef,
      callbacks,
      (r) => {
        const result = r.data?.sendResults?.sendResultsResult;
        const successCount = result?.sentRefTests.length ?? 0;
        if (successCount && this.manualUpdates()) this.refreshSchedules();
        return {
          successCount, failedCount: ids.length - successCount, errorCode: failureCode(result?.errors),
          failedIds: failedSelection(ids, result?.sentRefTests),
        };
      },
    );
  }

  generateReport(
    ids: string[],
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<IReportResult> = {},
    expectedFormats: readonly ReportFormat[] = this._features.reportFormats(),
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    return runMutation(
      this._sendReportGQL.mutate({
        variables: { input: { ids, expectedFormats: [...expectedFormats] } },
        fetchPolicy: 'no-cache',
      }),
      destroyRef,
      callbacks,
      (r) => {
        const res = r.data?.sendReport?.sendReportResult;
        return {
          success: res?.success ?? false,
          refTestCount: res?.refTestCount ?? 0,
          errorCode: res?.errorCode ?? undefined,
        };
      },
    );
  }

  resetRefTests(
    input: {
      ids: string[];
      resetType: RefTestResetType;
      regenerateToken: boolean;
    },
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<BatchOutcome> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    return runMutation(
      this._resetRefTestsGQL.mutate({
        variables: { input, includeResults: this.canViewResults() },
        fetchPolicy: 'no-cache',
        update: (_, { data }) => {
          if (data?.resetRefTests?.resetRefTestsResult?.successfullyReset) this._cacheUpdater.invalidateResults();
        },
      }),
      destroyRef,
      callbacks,
      (r) => {
        const res = r.data?.resetRefTests?.resetRefTestsResult;
        return {
          successCount: res?.successfullyReset ?? 0,
          failedCount: res?.failed ?? 0,
          errorCode: failureCode(res?.errors),
          failedIds: failedSelection(input.ids, res?.resetRefTests),
        };
      },
    );
  }

  reviveRefTests(
    ids: string[],
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<BatchOutcome> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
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
          errorCode: failureCode(res?.errors),
          failedIds: failedSelection(ids, res?.revivedRefTests),
        };
      },
    );
  }

  approveRefTests(
    ids: string[],
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<BatchOutcome> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    const transition = this._cacheUpdater.beginTransition('RefTestApproved', ids);
    return runMutation(
      this._approveRefTestsGQL.mutate({
        variables: { input: { ids } },
        update: (_, { data }) =>
          transition.confirm(data?.approveRefTests?.approveRefTestsResult?.approvedRefTests),
      }),
      destroyRef,
      transition.cancelOnError(callbacks),
      (r) => {
        const res = r.data?.approveRefTests?.approveRefTestsResult;
        return {
          successCount: res?.successfullyApproved ?? 0,
          failedCount: res?.failed ?? 0,
          errorCode: failureCode(res?.errors),
        };
      },
    );
  }

  rejectRefTests(
    ids: string[],
    reason: string,
    destroyRef: DestroyRef,
    callbacks: MutationCallbacks<{ successCount: number; failedCount: number }> = {},
  ): { loading: Signal<boolean>; success: Signal<boolean> } {
    const transition = this._cacheUpdater.beginTransition('RefTestRejected', ids);
    return runMutation(
      this._rejectRefTestsGQL.mutate({
        variables: { input: { ids, reason } },
        update: (_, { data }) =>
          transition.confirm(data?.rejectRefTests?.rejectRefTestsResult?.rejectedRefTests),
      }),
      destroyRef,
      transition.cancelOnError(callbacks),
      (r) => {
        const res = r.data?.rejectRefTests?.rejectRefTestsResult;
        return {
          successCount: res?.successfullyRejected ?? 0,
          failedCount: res?.failed ?? 0,
        };
      },
    );
  }

  /* ------------------------------------------------------------------------ */
  /* List subscription                                                        */
  /* ------------------------------------------------------------------------ */

  public subscribeToRefTestUpdates(destroyRef: DestroyRef): void {
    // The list service outlives its route. Updates that occurred while away have no replay.
    if (this._revalidateOnEntry && this._canView()) this._cacheUpdater.invalidateResults();
    this._revalidateOnEntry = false;
    destroyRef.onDestroy(() => {
      this._revalidateOnEntry = true;
      this._manualUpdates.set(false);
    });
    const polling = defer(() => {
      this._manualUpdates.set(true);
      return timer(30_000, 30_000).pipe(
        filter(() => this._document.visibilityState === 'visible' && !this.accessLost()),
        tap(() => this.refreshActiveQueries({ lists: true, counts: true })),
        ignoreElements(),
      );
    });
    let wasLive = this._live();
    combineLatest([
      this._access$.pipe(startWith(this._access()), distinctUntilChanged()),
      this._live$.pipe(startWith(wasLive), distinctUntilChanged()),
    ])
      .pipe(
        switchMap(([access, live]) => {
          this._manualUpdates.set(false);
          if (access === 'none') return EMPTY;
          if (wasLive !== live) {
            wasLive = live;
            this._cacheUpdater.clearSchedules(true);
          }
          if (!live) return polling;

          // The server can close a stream between two capability polls. Use bounded
          // authoritative reads until the next grant change or navigation.
          return concat(this._refTestsUpdatedGQL.subscribe({
            fetchPolicy: 'no-cache', variables: { includeResults: access === 'results' },
          }).pipe(
            catchError((error: unknown) => {
              this.handleAccessError(error);
              return EMPTY;
            }),
            map(result => access === this._access() && this._live() ? result : undefined),
          ), defer(() => {
            if (this.accessLost()) return EMPTY;
            this._cacheUpdater.clearSchedules(true);
            return polling;
          }));
        }),
        tap((result) => this.handleAccessError(result?.error)),
        map((r) => r?.data?.refTestsUpdated),
        tap((event) => {
          if (!event || this.accessLost()) return;
          this.syncQueryLoadingState();
          if (event.__typename === 'RefTestPublicationChanged' || event.__typename === 'ExamSessionPublicationChanged') {
            this._cacheUpdater.invalidateResults();
            return;
          }
          if (event.__typename === 'RefTestRescheduled' || event.__typename === 'ExamSessionRescheduled') {
            this.refreshSchedules();
            return;
          }
          this._cacheUpdater.replayPendingEvents();
          this._cacheUpdater.updateCacheFromSubscription(event, undefined, 'list');
        }),
        catchError((error: unknown) => {
          this.handleAccessError(error);
          return EMPTY;
        }),
        takeUntilDestroyed(destroyRef),
      )
      .subscribe();
  }
}
