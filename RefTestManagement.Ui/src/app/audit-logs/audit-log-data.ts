import { computed, DestroyRef, effect, inject, Service, signal, untracked } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { catchError, endWith, map, of, startWith, Subject, switchMap, takeUntil } from 'rxjs';
import {
  AuditLogDtoFilterInput,
  AuditLogDtoSortInput,
  GetAuditLogsGQL,
  SortEnumType,
} from '../../../graphql/generated';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { Permissions } from '../auth/models/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';

const PAGE_SIZE = 20;

function accessRefused(error: unknown): boolean {
  const failure = error as {
    status?: number;
    statusCode?: number;
    errors?: { extensions?: { code?: string } }[];
  } | null;
  return [401, 403].includes(failure?.statusCode ?? failure?.status ?? 0) ||
    !!failure?.errors?.some(item => {
      const code = item.extensions?.code;
      return code?.startsWith('AUTH_') || code === 'FORBIDDEN' ||
        code === 'FEATURE_DISABLED' || code === 'SETTINGS_UNAVAILABLE';
    });
}

@Service()
export class AuditLogData {
  private readonly _getAuditLogsGQL = inject(GetAuditLogsGQL);
  private readonly _queryRefresh = new Subject<void>();
  private readonly _retryError = signal<unknown | null>(null);

  readonly filter = signal<AuditLogDtoFilterInput | null>(null);
  readonly sortField = signal<string>('seqId');
  readonly sortDirection = signal<SortEnumType>('DESC');
  readonly loadingMore = signal(false);
  readonly loadMoreError = signal<unknown | null>(null);

  private readonly _permissions = inject(PermissionsService);
  private readonly _features = inject(FeatureCapabilities);
  private readonly _auth = inject(Auth);
  private readonly _viewer = computed(() => this._permissions.hasPermission(Permissions.AuditLogs.View) &&
    this._features.has('AuditBrowser') ? this._auth.user()?.sub : undefined);
  readonly available = computed(() => !!this._viewer());

  private readonly _suspended = signal(false);
  private readonly _stop = new Subject<void>();

  constructor() {
    const destroy = inject(DestroyRef);
    // A grant can be revoked while the watch is already absent. Never infer
    // revocation from a capability refresh that has not finished yet.
    effect(() => {
      if (!this._permissions.hasPermission(Permissions.AuditLogs.View) ||
          (!this._features.has('AuditBrowser') && (this._features.status?.() ?? 'ready') === 'ready')) {
        this._clearFilters();
      }
    });
    const session = this._auth.session;
    if (session) {
      destroy.onDestroy(session.onSuspend(() => this._pause()));
      destroy.onDestroy(session.onReady(() => this._suspended.set(false)));
      destroy.onDestroy(session.onRetire(() => this._clearFilters()));
    }
    destroy.onDestroy(() => {
      this._pause();
      this._clearFilters();
    });
  }

  private _pause(): void {
    // Drop the subscription synchronously, before aborting the network request.
    this._suspended.set(true);
    this._stop.next();
    this.loadingMore.set(false);
    this.loadMoreError.set(null);
    this._retryError.set(null);
  }

  private _clearFilters(): void {
    this.filter.set(null);
    this.sortField.set('seqId');
    this.sortDirection.set('DESC');
  }

  // A watch belongs to one authorized visit. Neither prior audit entries nor a late page
  // from a revoked visit may be recovered from Apollo's normalized cache.
  private readonly _watch = computed(() => {
    if (this._suspended() || !this._viewer()) return null;
    return untracked(() => this._getAuditLogsGQL.watch({
      variables: { first: PAGE_SIZE, order: this._buildOrder(), where: this.filter() },
      fetchPolicy: 'no-cache',
      context: { queryDeduplication: false },
    }));
  });

  private readonly _result = toSignal(
    toObservable(this._watch).pipe(
      switchMap(watch => {
        this.loadingMore.set(false);
        this.loadMoreError.set(null);
        this._retryError.set(null);
        if (!watch || watch !== this._watch()) {
          return of(null);
        }
        return this._queryRefresh.pipe(
          startWith(undefined),
          switchMap(() => watch.valueChanges.pipe(
            map(result => {
              this._retryError.set(result.error ?? null);
              return { watch, data: result.error ? null : result.data?.auditLogs ?? null,
                loading: result.loading, error: result.error ?? null };
            }),
            catchError((error: unknown) => {
              this._retryError.set(error);
              return of({ watch, data: null, loading: false, error });
            }),
          )),
          takeUntil(this._stop),
          endWith(null),
        );
      }),
    ),
  );
  readonly queryResult = computed(() => {
    const result = this._result();
    return result && result.watch === this._watch() && !this._retryError()
      ? result : { data: null, loading: this.available(), error: this._retryError() };
  });

  readonly queryError = computed(() => this._retryError() ?? this.queryResult().error);
  readonly loading = computed(() => !this.queryError() && this.queryResult().loading);

  applyFilter(where: AuditLogDtoFilterInput | null): void {
    if (this._suspended() || !this.available()) return;
    this.filter.set(where);
    this._watch()?.setVariables({ first: PAGE_SIZE, order: this._buildOrder(), where });
    this.loadMoreError.set(null);
    this._queryRefresh.next();
  }

  applySort(field: string): void {
    if (this._suspended() || !this.available()) return;
    if (this.sortField() === field) {
      this.sortDirection.update((d) => (d === 'ASC' ? 'DESC' : 'ASC'));
    } else {
      this.sortField.set(field);
      this.sortDirection.set('DESC');
    }
    this._watch()?.setVariables({
      first: PAGE_SIZE,
      order: this._buildOrder(),
      where: this.filter(),
    });
    this.loadMoreError.set(null);
    this._queryRefresh.next();
  }

  applyFullSort(field: string, direction: SortEnumType): void {
    if (this._suspended() || !this.available()) return;
    this.sortField.set(field);
    this.sortDirection.set(direction);
    this._watch()?.setVariables({
      first: PAGE_SIZE,
      order: this._buildOrder(),
      where: this.filter(),
    });
    this.loadMoreError.set(null);
    this._queryRefresh.next();
  }

  loadMore(): void {
    const pageInfo = this.queryResult().data?.pageInfo;
    const watch = this._watch();
    if (!watch || !pageInfo?.hasNextPage || this.loadingMore()) return;

    this.loadingMore.set(true);
    this.loadMoreError.set(null);
    void watch
      .fetchMore({
        updateQuery: (previous, { fetchMoreResult }) => {
          const next = fetchMoreResult?.auditLogs;
          if (!next || watch !== this._watch()) return previous;
          return { ...previous, auditLogs: {
            ...next, edges: [...(previous.auditLogs?.edges ?? []), ...(next.edges ?? [])],
          } };
        },
        variables: {
          first: PAGE_SIZE,
          after: pageInfo.endCursor,
          order: this._buildOrder(),
          where: this.filter(),
        },
      })
      .then(() => { if (watch === this._watch()) this.loadingMore.set(false); })
      .catch((error: unknown) => {
        if (watch !== this._watch()) return;
        this.loadingMore.set(false);
        // A transient failure loading the next page can be retried. A denial invalidates
        // the page the operator already has open too, including its copy controls.
        if (accessRefused(error)) {
          this._retryError.set(error);
          void this._features.refresh(true);
          return;
        }
        this.loadMoreError.set(error);
      });
  }

  retry(): void {
    const watch = this._watch();
    if (!watch) return;
    this._queryRefresh.next();
    void watch.refetch().catch((error: unknown) => {
      if (watch === this._watch()) this._retryError.set(error);
    });
  }

  refresh(): void {
    this.retry();
  }

  private _buildOrder(): AuditLogDtoSortInput[] {
    return [{ [this.sortField()]: this.sortDirection() } as AuditLogDtoSortInput];
  }
}
