import { DOCUMENT } from '@angular/common';
import { computed, DestroyRef, inject, linkedSignal, Service, signal } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { NavigationEnd, Router } from '@angular/router';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import {
  auditTime, BehaviorSubject, catchError, combineLatest, concat, defer, EMPTY, filter, firstValueFrom, fromEvent,
  ignoreElements, map, merge, Observable, of, pairwise, scan, startWith, Subject, switchMap, takeUntil, tap, timer,
} from 'rxjs';
import {
  AddExamSessionEntriesGQL,
  AddExamSessionEntriesInput,
  CreateExamSessionGQL,
  CreateExamSessionInput,
  ExamSessionsInvalidatedGQL,
  GetExamSessionGQL,
  GetExamSessionQuery,
  GetExamSessionResultsGQL,
  GetExamSessionResultsQuery,
  GetExamSessionsGQL,
  GetExamSessionsQuery,
  RetryExamSessionEntriesGQL,
  RetryExamSessionEntriesInput,
  SubmissionReceiptFragment,
} from '../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { RosterProblem, rosterProblemCodes } from '../ref-tests/create/roster/roster-validation';
import { RefTestCacheUpdater } from '../ref-tests/services/ref-test-cache-updater';
import { FeatureCapabilities } from '../services/feature-capabilities';

export type SessionDirectory = GetExamSessionsQuery['examSessions'];
export type SessionReceipt = SubmissionReceiptFragment;
export type SessionDetail = NonNullable<GetExamSessionQuery['examSession']>;
export type SessionResults = NonNullable<GetExamSessionResultsQuery['examSession']>;
export type RosterEntry = SessionDetail['roster']['nodes'][number];

const grants = Permissions.RefTests;
const denied = 'EXAM_SESSION_DENIED';
const retryable = 'EXAM_SESSION_RETRYABLE';
const readOptions = {
  fetchPolicy: 'no-cache',
  context: { queryDeduplication: false },
} as const;

/** Only definite pre-write refusals carry review information. Never keep the original response. */
export class RosterRefusal extends Error {
  constructor(
    readonly code: 'GROUP_SELECTION_STALE' | 'GROUP_SELECTION_UNAVAILABLE' | 'ROSTER_REVIEW_REQUIRED',
    readonly problems: readonly RosterProblem[] = [],
  ) {
    super(code);
  }
}

/** Resolve submitted positions against the exact captured row order, never a later form value. */
export function rosterRefusal(error: unknown, keys: readonly string[]): RosterRefusal | null {
  if (!CombinedGraphQLErrors.is(error) || error.errors.length !== 1) return null;
  const extensions = error.errors[0].extensions;
  const code = extensions?.['code'];
  if (code === 'GROUP_SELECTION_STALE' || code === 'GROUP_SELECTION_UNAVAILABLE') return new RosterRefusal(code);
  if (code !== 'ROSTER_REVIEW_REQUIRED') return null;

  const details = extensions?.['problems'];
  const problems: RosterProblem[] = [];
  if (Array.isArray(details) && details.length <= 1_000 && keys.length <= 200 &&
      keys.every(key => typeof key === 'string' && key.length > 0) && new Set(keys).size === keys.length) {
    for (const detail of details as unknown[]) {
      if (!detail || typeof detail !== 'object' || !('code' in detail) || !('positions' in detail)) continue;
      const category = rosterProblemCodes.find(candidate => candidate === detail.code);
      const positions = detail.positions;
      // Missing bindings and rejected acknowledgements can refer to the submission as
      // a whole. A row-specific conflict must always have valid submitted positions.
      if (!category || !Array.isArray(positions) || positions.length > keys.length ||
          (!positions.length && category !== 'ROSTER_INVALID_RESOLUTION' && category !== 'ROSTER_INVALID_BINDING' &&
            category !== 'ROSTER_INVALID_KEY' && category !== 'ROSTER_CAPACITY') ||
          positions.some(index => !Number.isInteger(index) || index < 0 || index >= keys.length) ||
          new Set(positions).size !== positions.length) continue;
      if (positions.length < 2 && (category === 'ROSTER_DUPLICATE' || category === 'ROSTER_SHARED_MAILBOX' ||
          category === 'ROSTER_NAMESAKE' || category === 'ROSTER_REPEATED_SOURCE')) continue;
      problems.push({ code: category, keys: positions.map(index => keys[index]) });
    }
  }
  return new RosterRefusal(code, problems);
}

/** Keep only fixed error codes. Never retain a server message, response or submitted variables. */
function errorCode(error: unknown): string {
  if (CombinedGraphQLErrors.is(error)) {
    const codes = error.errors.map(e => e.extensions?.['code']);
    if (codes.some(code => typeof code === 'string' && code.startsWith('AUTH_'))) return denied;
    for (const code of ['EXAM_SESSION_CHANGED', 'EXAM_SESSION_INVALID', 'EXAM_SESSION_LOCKED',
      'EXAM_SESSION_STALE', 'EXAM_SESSION_RETRY_UNAVAILABLE', 'EXAM_SESSION_WINDOW_CLOSED',
      'REFTEST_QUESTIONS_INVALID', 'REFTEST_QUESTIONS_MISSING', 'REFTEST_QUESTIONS_UNAVAILABLE',
      'REFTEST_SCHEDULE_INVALID', 'REFTEST_SCORING_STALE', 'REFTEST_SCORING_FORBIDDEN',
      'REFTEST_SCORING_INVALID', 'REFTEST_PUBLICATION_INVALID', 'REFTEST_PUBLICATION_FORBIDDEN',
      'REFTEST_PUBLICATION_STALE', 'CREATION_DEFAULTS_STALE', 'SETTINGS_UNAVAILABLE', 'FEATURE_DISABLED']) {
      if (codes.includes(code)) return code;
    }
  }
  if (error && typeof error === 'object') {
    const status = 'statusCode' in error ? error.statusCode : 'status' in error ? error.status : null;
    if (status === 401 || status === 403) return denied;
  }
  return retryable;
}

/** Uncached reads and writes. The only cross-route state is a single nonidentifying receipt. */
@Service()
export class ExamSessionData {
  private readonly permissions = inject(PermissionsService);
  private readonly features = inject(FeatureCapabilities);
  private readonly auth = inject(Auth);
  readonly staff = this.auth.session;
  private readonly retired = signal(false);
  private readonly stop = new Subject<void>();
  private readonly paused = new BehaviorSubject(false);
  private readonly resumed = new Subject<void>();
  private readonly router = inject(Router);
  private readonly listQuery = inject(GetExamSessionsGQL);
  private readonly rosterQuery = inject(GetExamSessionGQL);
  private readonly resultsQuery = inject(GetExamSessionResultsGQL);
  private readonly updates = inject(ExamSessionsInvalidatedGQL);
  private readonly cache = inject(RefTestCacheUpdater);
  private readonly createMutation = inject(CreateExamSessionGQL);
  private readonly addMutation = inject(AddExamSessionEntriesGQL);
  private readonly retryMutation = inject(RetryExamSessionEntriesGQL);
  private readonly view = inject(DOCUMENT).defaultView;
  private readonly live = computed(() => this.features.has('StaffLiveUpdates'));
  private readonly moveSession = computed(() => this.features.has('MoveSessionWindow'));
  private readonly fallback = signal(false);
  readonly manualUpdates = this.fallback.asReadonly();

  // Sign-in replacement permanently retires this service, even for the same subject.
  readonly viewerKey = computed(() => this.retired() || !this.auth.isAuthenticated()
    ? '' : this.auth.user()?.sub ?? '');
  readonly accessKey = computed(() => {
    const subject = this.viewerKey();
    if (!subject) return '';
    const permissions = [...(this.permissions.permissions() ?? [])];
    return JSON.stringify([subject, permissions.sort()]);
  });
  // Keep the exact request available while this viewer retains creation access.
  // The creator handles withdrawn group or override grants separately.
  readonly creationAccessKey = computed(() => {
    const subject = this.viewerKey();
    if (!subject) return '';
    return JSON.stringify([subject, ExamSessionAccess.create.map(grant => this.permissions.hasPermission(grant))]);
  });

  private readonly access$ = toObservable(this.accessKey);
  private readonly pending = linkedSignal<string, SessionReceipt | null>({
    source: this.accessKey, computation: () => null,
  });
  readonly online = toSignal(this.view
    ? merge(this.resumed, fromEvent(this.view, 'offline')).pipe(
        map(() => this.view!.navigator.onLine), takeUntil(this.stop))
    : EMPTY, { initialValue: this.view?.navigator.onLine ?? true });

  // Subscribe only on the directory or a session. An event contains no row data and
  // merely invalidates the current page; the server computes every total afresh.
  private readonly live$ = toObservable(this.live);
  private readonly changes$ = combineLatest([
    this.access$,
    this.router.events.pipe(filter(e => e instanceof NavigationEnd), startWith(null)),
    toObservable(this.online),
    this.live$,
    this.paused,
  ]).pipe(
    switchMap(([key, , online, live, paused]) => {
      this.fallback.set(false);
      if (paused || !key || key !== this.accessKey() || !online || !this.onSessionPage() || !this.permissions.hasPermission(grants.ViewList)
          || !(this.permissions.hasPermission(grants.ViewExamSession)
            || this.permissions.hasPermission(grants.ViewExamSessions))) return EMPTY;

      // Re-read the authoritative page when a stream ends. Keep checking while visible
      // so removals and consent withdrawals are picked up even without a focus event.
      const poll = defer(() => {
        this.fallback.set(true);
        return timer(30_000, 30_000).pipe(filter(() => this.view?.document.visibilityState === 'visible'));
      });
      if (!live) return poll;
      return concat(this.updates.subscribe({ fetchPolicy: 'no-cache' }).pipe(
        tap(event => {
          const type = event.data?.refTestsUpdated?.__typename;
          if (type === 'RefTestRescheduled' || type === 'ExamSessionRescheduled') this.invalidateSchedules();
        }),
        auditTime(500),
        catchError(() => EMPTY),
      ), of(null), poll);
    }),
  );
  readonly invalidated = toSignal(merge(
    this.changes$,
    merge(this.live$.pipe(pairwise()), toObservable(this.moveSession).pipe(pairwise())).pipe(
      filter(() => !!this.accessKey() && this.online() && this.onSessionPage()),
    ),
    // A permission change replaces session resources. Active RefTest watches can keep the
    // same variables and need to revalidate their snapshots after the shared cache is cleared.
    this.access$.pipe(pairwise(), filter(([previous]) => !!previous),
      tap(([, current]) => this.cache.clearSchedules(!!current)), ignoreElements()),
    this.resumed.pipe(
      filter(() => !!this.accessKey() && this.onSessionPage()),
      tap(() => this.invalidateSchedules()),
    ),
  ).pipe(
    filter(() => !this.paused.value && !this.staff?.locked()),
    scan(n => n + 1, 0),
    takeUntil(this.stop),
  ), { initialValue: 0 });

  constructor() {
    if (!this.staff) return;
    const destroy = inject(DestroyRef);
    destroy.onDestroy(this.staff.onSuspend(() => this.paused.next(true)));
    destroy.onDestroy(this.staff.onReady(() => {
      if (!this.paused.value || this.retired()) return;
      this.paused.next(false);
      this.resumed.next();
    }));
    destroy.onDestroy(this.staff.onRetire(() => {
      this.retired.set(true);
      this.stop.next();
      this.pending.set(null);
      this.fallback.set(false);
    }));
  }

  private onSessionPage(): boolean {
    return /^\/exam-sessions(?:[/?#]|$)/.test(this.router.url) && !/^\/exam-sessions\/create(?:[/?#]|$)/.test(this.router.url);
  }

  invalidateSchedules(): void {
    if (this.retired() || this.paused.value) return;
    this.cache.invalidateSchedules();
  }

  takeReceipt(id: string): SessionReceipt | null {
    const saved = this.pending();
    this.pending.set(null);
    return saved?.sessionId === id ? saved : null;
  }

  directory(after: string | null): Promise<SessionDirectory> {
    return this.request(ExamSessionAccess.directory, () =>
      this.listQuery.fetch({ ...readOptions, variables: { after } }).pipe(map(r => r.data?.examSessions)));
  }

  detail(id: string, after: string | null): Promise<SessionDetail | SessionResults | null> {
    const includeScheduleAction = this.permissions.hasPermission(grants.RescheduleExamSession) && this.moveSession();
    const includePublication = this.permissions.hasPermission(grants.ViewDetail);
    const variables = { id, after, includeScheduleAction };
    return this.request<SessionDetail | SessionResults | null>(ExamSessionAccess.detail, () =>
      this.permissions.hasPermission(grants.ViewDetail) || this.permissions.hasPermission(grants.ViewDetailQuestions)
        ? this.resultsQuery.fetch({ ...readOptions, variables: { ...variables, includePublication } }).pipe(map(r => r.data?.examSession))
        : this.rosterQuery.fetch({ ...readOptions, variables }).pipe(map(r => r.data?.examSession)));
  }

  async create(input: CreateExamSessionInput, replay = false): Promise<SessionReceipt> {
    const lifetime = this.staff?.lifetime;
    const identity = this.creationAccessKey();
    const required: string[] = [...ExamSessionAccess.create];
    if (input.scoringOverride) required.push(grants.ConfigureScoring);
    if (input.publicationOverride) required.push(grants.ConfigurePublication);
    // Apollo's useMutationLoading emits before the network response. Wait for the
    // receipt on all three commands so firstValueFrom cannot cancel the request.
    const receipt = await this.submit(required, () =>
      this.createMutation.mutate({ variables: { input }, fetchPolicy: 'no-cache' }).pipe(
        filter(r => !r.loading),
        map(r => r.data?.createExamSession.examSessionReceipt ?? undefined)), this.creationAccessKey,
      replay ? undefined : 'CreateSessions', input.groupRoster ? input.rows.map(row => row.rowKey) : undefined);
    // The caller can change while the shared list is invalidated after the response.
    // Never install a receipt in a different identity's linked signal.
    if (lifetime?.aborted || identity !== this.creationAccessKey()) throw new Error(denied);
    this.pending.set(receipt);
    return receipt;
  }

  add(input: AddExamSessionEntriesInput, replay = false): Promise<SessionReceipt> {
    return this.submit([...ExamSessionAccess.detail, grants.Create, grants.AddExamSessionEntries], () =>
      this.addMutation.mutate({ variables: { input }, fetchPolicy: 'no-cache' }).pipe(
        filter(r => !r.loading),
        map(r => r.data?.addExamSessionEntries.examSessionReceipt ?? undefined)), this.accessKey,
      replay ? undefined : 'AddSessionEntries');
  }

  retry(input: RetryExamSessionEntriesInput): Promise<SessionReceipt> {
    return this.submit([...ExamSessionAccess.detail, grants.Create, grants.RetryExamSessionEntries], () =>
      this.retryMutation.mutate({ variables: { input }, fetchPolicy: 'no-cache' }).pipe(
        filter(r => !r.loading),
        map(r => r.data?.retryExamSessionEntries.examSessionReceipt ?? undefined)));
  }

  private async submit(
    required: readonly string[],
    send: () => Observable<SessionReceipt | undefined>,
    identity = this.accessKey,
    feature?: 'CreateSessions' | 'AddSessionEntries',
    rosterKeys?: readonly string[],
  ): Promise<SessionReceipt> {
    const lifetime = this.staff?.lifetime;
    const receipt = await this.request(required, send, identity, feature, rosterKeys);
    if (lifetime?.aborted) throw new Error(denied);
    // The RefTests list is not subscribed while staff are working on a session.
    this.invalidateSchedules();
    return receipt;
  }

  private async request<T>(
    required: readonly string[],
    send: () => Observable<T | undefined>,
    identity = this.accessKey,
    feature?: 'CreateSessions' | 'AddSessionEntries',
    rosterKeys?: readonly string[],
  ): Promise<T> {
    const key = identity();
    const lifetime = this.staff?.lifetime;
    if (!key || !required.every(p => this.permissions.hasPermission(p))) throw new Error(denied);
    if (this.staff?.locked()) throw new Error(retryable);
    // The server checks authorization and committed request keys before admitting any
    // new work. A lost response must still be recoverable after a capability changes.
    if (feature && (!this.features.has(feature) ||
      (!this.permissions.hasPermission(grants.Approve) && !this.features.has('SubmitForApproval')))) {
      throw new Error(this.features.status() === 'ready' ? 'FEATURE_DISABLED' : 'SETTINGS_UNAVAILABLE');
    }
    try {
      const result = await firstValueFrom(send().pipe(
        takeUntil(this.access$.pipe(filter(() => identity() !== key))),
        takeUntil(lifetime ? fromEvent(lifetime, 'abort') : EMPTY),
      ));
      if (lifetime?.aborted) throw new Error(denied);
      if (key !== identity() || result === undefined) throw new Error();
      return result;
    } catch (error) {
      // The coordinator owns recovery. Never refresh or report a retired request.
      if (lifetime?.aborted || this.retired()) throw new Error(key === identity() ? retryable : denied);
      const code = key === identity() ? errorCode(error) : denied;
      if (code === denied) {
        this.pending.set(null);
        this.cache.clearSchedules();
        this.permissions.refresh();
      }
      if (rosterKeys && code === retryable) {
        const refusal = rosterRefusal(error, rosterKeys);
        if (refusal) {
          if (refusal.code === 'GROUP_SELECTION_UNAVAILABLE') void this.features.refresh(true);
          throw refusal;
        }
      }
      throw new Error(code);
    }
  }
}
