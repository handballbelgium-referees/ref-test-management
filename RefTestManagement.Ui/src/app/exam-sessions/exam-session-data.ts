import { DOCUMENT } from '@angular/common';
import { computed, inject, linkedSignal, Service } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { NavigationEnd, Router } from '@angular/router';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import {
  auditTime, catchError, combineLatest, EMPTY, filter, firstValueFrom, fromEvent, map,
  merge, Observable, of, scan, startWith, switchMap, takeUntil,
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

/** Keep only fixed error codes. Never retain a server message, response or submitted variables. */
function errorCode(error: unknown): string {
  if (CombinedGraphQLErrors.is(error)) {
    const codes = error.errors.map(e => e.extensions?.['code']);
    if (codes.some(code => typeof code === 'string' && code.startsWith('AUTH_'))) return denied;
    for (const code of ['EXAM_SESSION_CHANGED', 'EXAM_SESSION_INVALID', 'EXAM_SESSION_LOCKED',
      'EXAM_SESSION_STALE', 'EXAM_SESSION_RETRY_UNAVAILABLE']) {
      if (codes.includes(code)) return code;
    }
  }
  if (error && typeof error === 'object' && 'status' in error &&
    (error.status === 401 || error.status === 403)) return denied;
  return retryable;
}

/** Uncached reads and writes. The only cross-route state is a single nonidentifying receipt. */
@Service()
export class ExamSessionData {
  private readonly permissions = inject(PermissionsService);
  private readonly auth = inject(Auth);
  private readonly router = inject(Router);
  private readonly listQuery = inject(GetExamSessionsGQL);
  private readonly rosterQuery = inject(GetExamSessionGQL);
  private readonly resultsQuery = inject(GetExamSessionResultsGQL);
  private readonly updates = inject(ExamSessionsInvalidatedGQL);
  private readonly createMutation = inject(CreateExamSessionGQL);
  private readonly addMutation = inject(AddExamSessionEntriesGQL);
  private readonly retryMutation = inject(RetryExamSessionEntriesGQL);
  private readonly view = inject(DOCUMENT).defaultView;

  // A routine refresh with unchanged grants must not destroy an in-progress review.
  readonly accessKey = computed(() => this.auth.isAuthenticated()
    ? JSON.stringify([this.auth.user()?.sub, [...(this.permissions.permissions() ?? [])].sort()])
    : '');
  private readonly access$ = toObservable(this.accessKey);
  private readonly pending = linkedSignal<string, SessionReceipt | null>({
    source: this.accessKey, computation: () => null,
  });
  readonly online = toSignal(this.view
    ? merge(fromEvent(this.view, 'online'), fromEvent(this.view, 'offline')).pipe(
        map(() => this.view!.navigator.onLine))
    : EMPTY, { initialValue: this.view?.navigator.onLine ?? true });

  // Subscribe only on the directory or a session. An event contains no row data and
  // merely invalidates the current page; the server computes every total afresh.
  private readonly changes$ = combineLatest([
    this.access$,
    this.router.events.pipe(filter(e => e instanceof NavigationEnd), startWith(null)),
    toObservable(this.online),
  ]).pipe(
    switchMap(([key, , online]) =>
      key && online && /^\/exam-sessions(?:[/?#]|$)/.test(this.router.url)
        && this.permissions.hasPermission(grants.ViewList)
        && (this.permissions.hasPermission(grants.ViewExamSession)
          || this.permissions.hasPermission(grants.ViewExamSessions))
        ? this.updates.subscribe({ fetchPolicy: 'no-cache' }).pipe(auditTime(500), catchError(() => EMPTY))
        : EMPTY),
  );
  readonly invalidated = toSignal(merge(
    this.changes$,
    this.view ? fromEvent(this.view, 'focus') : EMPTY,
    this.view ? fromEvent(this.view, 'online') : EMPTY,
  ).pipe(scan(n => n + 1, 0)), { initialValue: 0 });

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
    const options = { ...readOptions, variables: { id, after } };
    return this.request<SessionDetail | SessionResults | null>(ExamSessionAccess.detail, () =>
      this.permissions.hasPermission(grants.ViewDetail) || this.permissions.hasPermission(grants.ViewDetailQuestions)
        ? this.resultsQuery.fetch(options).pipe(map(r => r.data?.examSession))
        : this.rosterQuery.fetch(options).pipe(map(r => r.data?.examSession)));
  }

  async create(input: CreateExamSessionInput): Promise<SessionReceipt> {
    // Apollo's useMutationLoading emits before the network response. Wait for the
    // receipt on all three commands so firstValueFrom cannot cancel the request.
    const receipt = await this.request<SessionReceipt>(ExamSessionAccess.create, () =>
      this.createMutation.mutate({ variables: { input }, fetchPolicy: 'no-cache' }).pipe(
        filter(r => !r.loading),
        map(r => r.data?.createExamSession.examSessionReceipt ?? undefined)));
    this.pending.set(receipt);
    return receipt;
  }

  add(input: AddExamSessionEntriesInput): Promise<SessionReceipt> {
    return this.request([...ExamSessionAccess.detail, grants.Create, grants.AddExamSessionEntries], () =>
      this.addMutation.mutate({ variables: { input }, fetchPolicy: 'no-cache' }).pipe(
        filter(r => !r.loading),
        map(r => r.data?.addExamSessionEntries.examSessionReceipt ?? undefined)));
  }

  retry(input: RetryExamSessionEntriesInput): Promise<SessionReceipt> {
    return this.request([...ExamSessionAccess.detail, grants.Create, grants.RetryExamSessionEntries], () =>
      this.retryMutation.mutate({ variables: { input }, fetchPolicy: 'no-cache' }).pipe(
        filter(r => !r.loading),
        map(r => r.data?.retryExamSessionEntries.examSessionReceipt ?? undefined)));
  }

  private async request<T>(required: readonly string[], send: () => Observable<T | undefined>): Promise<T> {
    const key = this.accessKey();
    if (!key || !required.every(p => this.permissions.hasPermission(p))) throw new Error(denied);
    try {
      const result = await firstValueFrom(send().pipe(takeUntil(this.access$.pipe(filter(() => this.accessKey() !== key)))));
      if (key !== this.accessKey() || result === undefined) throw new Error();
      return result;
    } catch (error) {
      const code = key === this.accessKey() ? errorCode(error) : denied;
      if (code === denied) {
        this.pending.set(null);
        this.permissions.refresh();
      }
      throw new Error(code);
    }
  }
}
