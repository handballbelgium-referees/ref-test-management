import { DestroyRef, inject, Service, signal, untracked } from '@angular/core';
import { ApolloCache, ApolloLink } from '@apollo/client';
import { Apollo } from 'apollo-angular';
import {
  DeleteRefTestsMutation,
  RefTestStatus,
} from '../../../../graphql/generated';
import { MutationCallbacks } from '../../shared/utils/apollo-utils';
import { Permissions } from '../../auth/models/permissions';
import { Auth } from '../../auth/services/auth';
import { PermissionsService } from '../../auth/services/permissions';
import { FeatureCapabilities } from '../../services/feature-capabilities';
import { RefTestLocalStateManager } from '../list/services/ref-test-local-state-manager';
import { RefTestSelectionManager } from '../list/services/ref-test-selection-manager';
import { defer, from, Observable, Subject, takeUntil, tap } from 'rxjs';
import {
  getRefTestCacheStatus,
  invalidatesResult,
  planRefTestCacheUpdate,
  RefTestCacheSnapshot,
} from './ref-test-cache-planner';
import { RefTestCacheWriter } from './ref-test-cache-writer';

type RefTestSubscriptionEvent = {
  readonly __typename: string;
  readonly id: string;
  readonly status?: RefTestStatus;
  readonly [field: string]: unknown;
};

type RefTestSubscriptionSource = 'list' | 'detail';

type PendingRefTestSubscriptionEvent = {
  readonly event: RefTestSubscriptionEvent;
  readonly detailBefore?: unknown;
  readonly source: RefTestSubscriptionSource | 'mutation';
  readonly cacheBaselineUncertain: boolean;
};

export type RefTestCacheRefresh = {
  readonly lists: boolean;
  readonly counts: boolean;
};

type RefTestTransitionEventType =
  | 'RefTestApproved'
  | 'RefTestRejected'
  | 'RefTestRevived';

type PendingRefTestTransition = {
  readonly eventType: RefTestTransitionEventType;
  readonly before: RefTestCacheSnapshot;
};

type RefTestTransitionRow = { readonly id: string; readonly createdAt?: unknown };

/** Tracks one local mutation whose subscription event may still be pending. */
export type RefTestTransition = {
  /**
   * Mutation `update` hook, run after the response is written. Rows the server did not
   * transition are forgotten, and a returned CreatedAt supersedes any stale marker.
   */
  readonly confirm: (rows: readonly RefTestTransitionRow[] | null | undefined) => void;
  /** Wraps mutation callbacks so a failed mutation forgets its pre-mutation snapshots. */
  readonly cancelOnError: <T>(callbacks: MutationCallbacks<T>) => MutationCallbacks<T>;
};

/**
 * Approval and revival replace CreatedAt without always reporting its new value.
 */
const CREATED_AT_REPLACING_EVENTS: ReadonlySet<string> = new Set([
  'RefTestApproved',
  'RefTestRevived',
]);

/** Applies RefTest subscription and deletion events to the production Apollo cache policy. */
@Service()
export class RefTestCacheUpdater {
  private readonly _session = inject(Auth).session;
  private readonly _discarded = new Subject<void>();
  private _suspended = false;
  private _retired = false;
  private readonly _apollo = inject(Apollo);
  private readonly _cacheWriter = inject(RefTestCacheWriter);
  private readonly _permissions = inject(PermissionsService);
  private readonly _features = inject(FeatureCapabilities);
  readonly canViewResults = this._cacheWriter.canViewResults;
  readonly listFilter = this._cacheWriter.listFilter;
  private readonly _revision = signal(0);
  readonly revision = this._revision.asReadonly();
  private readonly _localState = inject(RefTestLocalStateManager);
  private readonly _selection = inject(RefTestSelectionManager);
  private _scheduleRefreshPending = false;
  /** Local deletes awaiting their mutation response, which is their sole cache updater. */
  private readonly _pendingDeleteIds = new Set<string>();
  private readonly _processedSubscriptionDeleteIds = new Set<string>();
  private readonly _subscriptionStatuses = new Map<string, RefTestStatus>();
  private readonly _pendingSubscriptionEvents: PendingRefTestSubscriptionEvent[] = [];
  private readonly _refreshRequests = new Subject<RefTestCacheRefresh>();
  private readonly _detailQueriesLoading = new Set<string>();
  private _listQueryLoading = false;
  private _countsQueryLoading = false;
  private _listReadsInFlight = 0;
  private _countsReadsInFlight = 0;
  private _replayingPendingEvents = false;
  private _cacheInvalidatedDuringReplay = false;
  private _deferredRefresh: RefTestCacheRefresh | null = null;
  /** Pre-mutation state of local transitions whose event has not been applied yet. */
  private readonly _pendingTransitions = new Map<string, PendingRefTestTransition>();
  /**
   * Cached CreatedAt values (by id) the server has since replaced. The cache keeps them because
   * removing a selected field would trigger a refetch; ordering ignores a value only while the
   * cache still holds it, so any different value from a query or mutation response restores it.
   */
  private readonly _staleCreatedAt = new Map<string, unknown>();

  public readonly refreshRequests = this._refreshRequests.asObservable();

  constructor() {
    if (!this._session) return;
    const destroy = inject(DestroyRef);
    destroy.onDestroy(this._session.onSuspend(() => {
      this._suspended = true;
      this._discarded.next();
      this._scheduleRefreshPending = false;
      this._deferredRefresh = null;
      this._listQueryLoading = this._countsQueryLoading = false;
      this._listReadsInFlight = this._countsReadsInFlight = 0;
      this._detailQueriesLoading.clear();
      this._pendingDeleteIds.clear();
      this._processedSubscriptionDeleteIds.clear();
      this.discardEvents();
    }));
    destroy.onDestroy(this._session.onReady(() => {
      if (!this._suspended || this._retired) return;
      this._suspended = false;
      // Watches restart with authoritative first pages. Never append an older page to them.
      this._localState.resetAllState();
    }));
    destroy.onDestroy(this._session.onRetire(() => {
      if (this._retired) return;
      this._retired = true;
      this._refreshRequests.complete();
      this._selection.clearSelection();
      this.discardPages();
    }));
  }

  /** A request already running at invalidation cannot certify a new result. */
  public readRevision(): number {
    return this._scheduleRefreshPending ? -1 : untracked(this.revision);
  }

  /** Clear all retained snapshots. A permission poll can leave existing watches authorized
   * with unchanged variables, so refresh those explicitly. A denial must never retry itself. */
  public clearSchedules(revalidate = false): void {
    if (this._retired) return;
    this._scheduleRefreshPending = false;
    this._deferredRefresh = null;
    this._selection.clearSelection();
    this.discardEvents();
    if (revalidate) this.invalidateSchedules();
    else this.discardPages();
  }

  /** A list-only grant change must not reset an authorized editor's revision. */
  public clearListPages(): void {
    this._selection.clearSelection();
    this._localState.resetAllState();
    this.discardEvents();
    const cache = this._apollo.client.cache;
    cache.evict({ id: 'ROOT_QUERY', fieldName: 'refTests', broadcast: false });
    cache.gc();
  }

  private discardEvents(): void {
    this._pendingSubscriptionEvents.length = 0;
    this._pendingTransitions.clear();
    this._subscriptionStatuses.clear();
    this._staleCreatedAt.clear();
  }

  private discardPages(): void {
    this._revision.update(value => value + 1);
    this._localState.resetAllState();
    this._cacheWriter.evictSchedules(this._apollo.client.cache);
  }

  public invalidateSchedules(): void {
    if (this._suspended) return;
    this.discardPages();
    // A pre-change response (including fetchMore) could otherwise repopulate stale pages.
    if (this.hasListOrCountsReadInFlight() || this._detailQueriesLoading.size > 0) {
      this._scheduleRefreshPending = true;
      return;
    }
    this._scheduleRefreshPending = false;
    this.requestRefresh({ lists: true, counts: true });
    this.refreshActiveDetail();
  }

  /** Neither completion nor reset events identify the completion they supersede. Never merge
   * their fields into a newer attempt, even if a legacy publisher still supplies the scores. */
  public invalidateResults(): void {
    this.discardEvents();
    this.invalidateSchedules();
  }

  /** Transition events omit the version and permission-dependent eligibility fields. */
  public refreshActiveDetail(): void {
    if (this._suspended || !this._permissions.hasPermission(Permissions.RefTests.ViewDetail)) return;
    const lifetime = this._session?.lifetime;
    for (const query of this._apollo.client.getObservableQueries('active')) {
      if (query.queryName === 'GetRefTestById') {
        // A refresh may narrow the active watch. Only a fresh no-cache watch can
        // add questions after review is re-enabled or access is granted again.
        void query.refetch({
          skipQuestions: query.variables?.['skipQuestions'] !== false ||
            !this._permissions.hasPermission(Permissions.RefTests.ViewDetailQuestions) ||
            !this._features.has('StaffQuestionReview'),
          includeScheduleAction: this._permissions.hasPermission(Permissions.RefTests.Reschedule) &&
            this._features.has('MoveAttemptWindow'),
        }).catch(() => {
          if (!lifetime?.aborted) this.clearSchedules();
        });
      }
    }
  }

  public markPendingDeletes(ids: readonly string[]): void {
    if (this._suspended) return;
    for (const id of ids) this._pendingDeleteIds.add(id);
  }

  public clearPendingDeletes(ids: readonly string[]): void {
    for (const id of ids) this._pendingDeleteIds.delete(id);
  }

  /**
   * Snapshots rows before a local approve, reject or revive mutation. The mutation
   * response can normalize the new status before the matching event arrives, which would hide
   * the transition from the counters and list edges. The first matching event applied for a row
   * consumes its snapshot as the pre-transition state, so whichever arrives first yields exactly
   * one transition and a duplicate delivery falls back to the cache. Completion deliberately
   * does not clear the snapshots: it also fires when the caller is destroyed before the response
   * arrives, and the event may legitimately follow the response.
   */
  public beginTransition(
    eventType: RefTestTransitionEventType,
    ids: readonly string[],
  ): RefTestTransition {
    const lifetime = this._session?.lifetime;
    const cache = this._apollo.client.cache;
    const started = new Map<string, PendingRefTestTransition>();
    for (const id of this._suspended ? [] : ids) {
      const { snapshot } = this._cacheWriter.readSnapshot(cache, id);
      if (!snapshot) continue;

      const transition = { eventType, before: snapshot };
      started.set(id, transition);
      this._pendingTransitions.set(id, transition);
    }

    const forget = (id: string) => {
      if (this._pendingTransitions.get(id) === started.get(id)) {
        this._pendingTransitions.delete(id);
      }
    };

    return {
      confirm: (rows) => {
        if (lifetime?.aborted) return;
        const confirmed = new Set<string>();
        for (const row of rows ?? []) {
          confirmed.add(row.id);
          if (row.createdAt !== undefined) this._staleCreatedAt.delete(row.id);
        }
        for (const id of started.keys()) {
          if (!confirmed.has(id)) forget(id);
        }
      },
      cancelOnError: (callbacks) => ({
        ...callbacks,
        onError: (error) => {
          for (const id of started.keys()) forget(id);
          callbacks.onError?.(error);
        },
      }),
    };
  }

  public updateDeleteCache(
    cache: ApolloCache,
    { data }: ApolloLink.Result<DeleteRefTestsMutation>,
  ): void {
    if (this._suspended) return;
    const deleted = data?.deleteRefTests?.deleteRefTestsResult?.deletedRefTests ?? [];

    for (const item of deleted) {
      this._pendingDeleteIds.delete(item.id);
      this.applySubscriptionEvent(
        cache,
        { __typename: 'RefTestDeleted', id: item.id, status: item.status },
        undefined,
        'mutation',
      );
    }
  }

  public updateCacheFromSubscription(
    event: RefTestSubscriptionEvent,
    detailBefore?: unknown,
    source: RefTestSubscriptionSource = 'detail',
  ): boolean {
    if (this._suspended) return false;
    if (invalidatesResult(event.__typename)) {
      this.invalidateResults();
      return true;
    }
    return this.applySubscriptionEvent(this._apollo.client.cache, event, detailBefore, source);
  }

  public buildCountsVariables() {
    return this._cacheWriter.buildCountsVariables();
  }

  public setListQueryLoading(loading: boolean): void {
    this._listQueryLoading = loading;
  }

  public setCountsQueryLoading(loading: boolean): void {
    this._countsQueryLoading = loading;
  }

  public setDetailQueryLoading(id: string, loading: boolean): void {
    if (this._suspended) return;
    if (loading) this._detailQueriesLoading.add(id);
    else this._detailQueriesLoading.delete(id);
  }

  public trackListRead<T>(read: () => Promise<T>): Observable<T> {
    return this.trackRead(
      read,
      () => this._listReadsInFlight++,
      () => this._listReadsInFlight--,
    );
  }

  public trackCountsRead<T>(read: () => Promise<T>): Observable<T> {
    return this.trackRead(
      read,
      () => this._countsReadsInFlight++,
      () => this._countsReadsInFlight--,
    );
  }

  /** Replays events received before query data was available or while a read was in flight. */
  public replayPendingEvents(): void {
    if (this._suspended || this.hasListOrCountsReadInFlight()) return;
    if (this._scheduleRefreshPending && this._detailQueriesLoading.size === 0) {
      this.invalidateSchedules();
      return;
    }
    const pending = this._pendingSubscriptionEvents.splice(0);
    const cache = this._apollo.client.cache;
    this._replayingPendingEvents = true;
    this._cacheInvalidatedDuringReplay = false;
    try {
      for (let index = 0; index < pending.length; index++) {
        const queued = pending[index];
        if (
          this._detailQueriesLoading.has(queued.event.id) ||
          (!this._cacheInvalidatedDuringReplay && !this.hasRequiredCache(cache, queued))
        ) {
          this._pendingSubscriptionEvents.push(...pending.slice(index));
          break;
        }
        this.applySubscriptionEvent(
          cache,
          queued.event,
          queued.detailBefore,
          queued.source,
          true,
          queued.cacheBaselineUncertain,
        );
      }
    } finally {
      this._replayingPendingEvents = false;
      this._cacheInvalidatedDuringReplay = false;
      if (this._deferredRefresh) {
        const refresh = this._deferredRefresh;
        this._deferredRefresh = null;
        this._refreshRequests.next(refresh);
      }
    }
  }

  private trackRead<T>(
    read: () => Promise<T>,
    start: () => void,
    finish: () => void,
  ): Observable<T> {
    const lifetime = this._session?.lifetime;
    return new Observable<T>((subscriber) => {
      if (this._suspended || lifetime?.aborted) return subscriber.complete();
      const revision = this.readRevision();
      start();
      let finished = false;
      const finishRead = () => {
        if (finished) return;
        finished = true;
        if (lifetime?.aborted) {
          if (this._retired) this._cacheWriter.evictSchedules(this._apollo.client.cache);
          return;
        }
        finish();
        if (revision !== this.readRevision()) this._cacheWriter.evictSchedules(this._apollo.client.cache);
        this.replayPendingEvents();
      };

      // Apollo's Promise requests continue after unsubscribe; keep tracking until they settle.
      defer(() => from(read()))
        .pipe(
          tap({
            next: finishRead,
            error: finishRead,
            complete: finishRead,
          }),
        )
        .subscribe({
          next: (value) => subscriber.next(value),
          error: (error) => subscriber.error(error),
          complete: () => subscriber.complete(),
        });
    }).pipe(takeUntil(this._discarded));
  }

  private hasListOrCountsReadInFlight(): boolean {
    return (
      this._listQueryLoading ||
      this._countsQueryLoading ||
      this._listReadsInFlight > 0 ||
      this._countsReadsInFlight > 0
    );
  }

  private hasReadInFlight(id: string): boolean {
    return this.hasListOrCountsReadInFlight() || this._detailQueriesLoading.has(id);
  }

  private hasRequiredCache(
    cache: ApolloCache,
    queued: PendingRefTestSubscriptionEvent,
  ): boolean {
    if (queued.source === 'detail') {
      return Boolean(
        this._cacheWriter.readSnapshot(cache, queued.event.id).snapshot ||
          this.toSnapshot(queued.detailBefore, queued.event.id),
      );
    }

    const cachedLists = this._cacheWriter.readCachedLists(cache);
    const activeStatus = this.listFilter().status;
    return (
      Boolean(cachedLists.get(activeStatus)?.refTests) && this._cacheWriter.hasCachedCounts(cache)
    );
  }

  private requestRefresh(refresh: RefTestCacheRefresh): void {
    if (!refresh.lists && !refresh.counts) return;
    if (this._replayingPendingEvents) {
      this._deferredRefresh = {
        lists: Boolean(this._deferredRefresh?.lists || refresh.lists),
        counts: Boolean(this._deferredRefresh?.counts || refresh.counts),
      };
      return;
    }
    this._refreshRequests.next(refresh);
  }

  private applySubscriptionEvent(
    cache: ApolloCache,
    event: RefTestSubscriptionEvent,
    detailBefore?: unknown,
    source: RefTestSubscriptionSource | 'mutation' = 'detail',
    replayed = false,
    cacheBaselineUncertain = false,
  ): boolean {
    if (event.__typename === 'RefTestDeleted') {
      if (this._pendingDeleteIds.has(event.id) && source !== 'mutation') return true;
      if (this._processedSubscriptionDeleteIds.has(event.id)) return true;
    }

    const { entityId, snapshot: cachedBefore } = this._cacheWriter.readSnapshot(cache, event.id);
    const rememberedStatus = this._subscriptionStatuses.get(event.id);
    const before = this.mergeSnapshots(
      this.mergeSnapshots(
        rememberedStatus === undefined
          ? null
          : { __typename: 'RefTest', id: event.id, status: rememberedStatus },
        this.toSnapshot(detailBefore, event.id),
        event.id,
      ),
      cachedBefore,
      event.id,
    );
    const eventFields = event as unknown as Record<string, unknown>;
    const isDeleted = event.__typename === 'RefTestDeleted';
    const patch = this.getSubscriptionPatch(event.__typename, eventFields);

    if (patch === null) return false;

    const cachedLists = this._cacheWriter.readCachedLists(cache);
    const hasDetailBefore = this.toSnapshot(detailBefore, event.id) !== null;
    const readInFlight = this.hasReadInFlight(event.id);
    const queued = {
      event,
      detailBefore,
      source,
      cacheBaselineUncertain: cacheBaselineUncertain || readInFlight,
    };
    const cacheInvalidatedDuringReplay =
      replayed && this._replayingPendingEvents && this._cacheInvalidatedDuringReplay;
    if (
      readInFlight ||
      (!cacheInvalidatedDuringReplay && !this.hasRequiredCache(cache, queued))
    ) {
      this._pendingSubscriptionEvents.push(queued);
      return true;
    }

    let current = before;
    if (current?.['status'] === undefined) {
      const previousStatus = this.getPreviousStatus(event.__typename, eventFields);
      if (previousStatus !== undefined) {
        current = this.mergeSnapshots(current, { status: previousStatus }, event.id);
      }
    }

    // A cached status that already equals the event's means a mutation response or an earlier
    // delivery of this event got here first, so the cache can no longer show the transition.
    const advanced = patch['status'] !== undefined && before?.['status'] === patch['status'];
    const transition = this.claimTransition(event.__typename, event.id);
    const previous =
      advanced && transition ? this.mergeSnapshots(current, transition.before, event.id) : current;

    if (
      !advanced &&
      CREATED_AT_REPLACING_EVENTS.has(event.__typename) &&
      patch['createdAt'] === undefined
    ) {
      const createdAt = current?.['createdAt'];
      if (createdAt !== undefined) this._staleCreatedAt.set(event.id, createdAt);
    }

    const beforeIsAbsent = event.__typename === 'RefTestCreated' && previous === null;
    const after = isDeleted
      ? null
      : ({
          ...(current ?? {}),
          ...patch,
          __typename: 'RefTest',
          id: event.id,
        } as RefTestCacheSnapshot);
    const planned = planRefTestCacheUpdate({
      cachedLists,
      id: event.id,
      before: previous,
      after,
      patch,
      beforeIsAbsent,
      afterIsAbsent: isDeleted,
      isDeleted,
      filter: this.listFilter(),
      staleCreatedAt: this._staleCreatedAt,
    });
    // A detail query can normalize the event target before replay, hiding membership/order changes.
    const plan = queued.cacheBaselineUncertain
      ? { ...planned, invalidateLists: true, invalidateCounts: true }
      : planned;

    this._cacheWriter.applyPlan(cache, {
      id: event.id,
      entityId,
      after,
      patch,
      eventType: event.__typename,
      isDeleted,
      plan,
    });
    if (plan.invalidateLists || plan.invalidateCounts) {
      if (this._replayingPendingEvents) this._cacheInvalidatedDuringReplay = true;
      this.requestRefresh({
        lists: plan.invalidateLists,
        counts: plan.invalidateCounts,
      });
    }

    if (isDeleted) {
      this._subscriptionStatuses.delete(event.id);
      this._pendingTransitions.delete(event.id);
      this._staleCreatedAt.delete(event.id);
      this._processedSubscriptionDeleteIds.add(event.id);
    } else {
      const status = getRefTestCacheStatus(after?.['status']);
      if (status !== undefined) this._subscriptionStatuses.set(event.id, status);
    }
    return true;
  }

  /** Takes the pre-mutation snapshot of the matching local transition, if one is pending. */
  private claimTransition(
    eventType: string,
    id: string,
  ): PendingRefTestTransition | undefined {
    const transition = this._pendingTransitions.get(id);
    if (transition?.eventType !== eventType) return undefined;

    this._pendingTransitions.delete(id);
    return transition;
  }

  private getPreviousStatus(
    eventType: string,
    event: Record<string, unknown>,
  ): RefTestStatus | undefined {
    switch (eventType) {
      case 'RefTestStarted':
      case 'RefTestExpired':
        return 'PENDING';
      case 'RefTestRevived':
        return 'EXPIRED';
      case 'RefTestRejected':
        return 'PENDING_APPROVAL';
      case 'RefTestAnonymized':
      case 'RefTestDeleted':
        return getRefTestCacheStatus(event['status']);
      case 'RefTestApproved':
        return getRefTestCacheStatus(event['oldStatus']);
      default:
        return undefined;
    }
  }

  private toSnapshot(value: unknown, id: string): RefTestCacheSnapshot | null {
    if (typeof value !== 'object' || value === null) return null;

    const snapshot = value as Record<string, unknown>;
    if (snapshot['id'] !== id || snapshot['__typename'] !== 'RefTest') return null;
    return snapshot as RefTestCacheSnapshot;
  }

  private mergeSnapshots(
    cached: RefTestCacheSnapshot | null,
    supplied: RefTestCacheSnapshot | Record<string, unknown> | null,
    id: string,
  ): RefTestCacheSnapshot | null {
    if (!cached && !supplied) return null;

    const merged: Record<string, unknown> = { ...(cached ?? {}) };
    for (const [field, value] of Object.entries(supplied ?? {})) {
      if (value !== undefined) merged[field] = value;
    }
    merged['__typename'] = 'RefTest';
    merged['id'] = id;
    return merged as RefTestCacheSnapshot;
  }

  private getSubscriptionPatch(
    eventType: string,
    event: Record<string, unknown>,
  ): Record<string, unknown> | null {
    const patch: Record<string, unknown> = {};
    const copy = (field: string, target = field) => {
      const value = event[field];
      if (value !== undefined) patch[target] = value;
    };

    switch (eventType) {
      case 'RefTestStarted':
        copy('status');
        copy('startedAt');
        break;
      case 'RefTestExpired':
        copy('status');
        break;
      case 'RefTestInvitationSent':
        patch['invitationSent'] = true;
        break;
      case 'RefTestResultSent':
        if (this.canViewResults()) patch['resultsSent'] = true;
        break;
      case 'RefTestDeleted':
        break;
      case 'RefTestAnonymized': {
        copy('status');
        copy('name');
        copy('email');
        patch['isAnonymized'] = true;
        patch['rejectionReason'] = null;
        const name = event['name'];
        if (typeof name === 'string') {
          const separator = name.indexOf(' ');
          if (separator >= 0) {
            patch['firstName'] = name.slice(0, separator);
            patch['lastName'] = name.slice(separator + 1);
          }
        }
        break;
      }
      case 'RefTestRevived':
        copy('status');
        if (patch['status'] === undefined) patch['status'] = 'PENDING';
        copy('createdAt');
        copy('invitationSent');
        if (patch['invitationSent'] === undefined) patch['invitationSent'] = false;
        break;
      case 'RefTestCreated': {
        copy('name');
        copy('firstName');
        copy('lastName');
        copy('email');
        copy('invitationSent');
        if (this.canViewResults()) copy('resultsSent');
        copy('sendInvitationsAutomatically');
        copy('sendResultsAutomatically');
        copy('status');
        copy('createdAt');
        copy('scheduledAt');
        copy('numberOfQuestions');
        copy('maxTimeInMinutes');
        if (event['titleId'] !== undefined) {
          patch['title'] =
            event['titleId'] === null
              ? null
              : {
                  __typename: 'RefTestTitleDto',
                  id: event['titleId'],
                  value: event['titleValue'] ?? '',
                };
        }
        break;
      }
      case 'RefTestApproved':
        copy('status');
        copy('createdAt');
        patch['rejectionReason'] = null;
        break;
      case 'RefTestRejected':
        copy('status');
        if (this.canViewResults()) copy('reason', 'rejectionReason');
        break;
      default:
        return null;
    }

    return patch;
  }
}
