import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { computed, DestroyRef, DOCUMENT, inject, Service, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { NavigationCancel, NavigationEnd, NavigationError, NavigationStart, Router } from '@angular/router';
import { catchError, filter, firstValueFrom, fromEvent, map, merge, of, Subject, takeUntil, timer } from 'rxjs';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';

// Only action IDs intentionally projected by StaffCapabilities belong in the staff client.
const version2Actions = [
  'CreateStandalone', 'CreateBatch', 'CreateSessions', 'AddSessionEntries', 'SubmitForApproval',
  'PasteParticipants', 'SuggestTitles', 'SearchQuestions', 'LookupQuestions', 'ChangeConfiguration',
  'ChooseQuestions', 'PasteQuestions', 'IndividualDraw', 'RedrawQuestions', 'CustomWindows',
  'CustomScoring', 'CustomPublication', 'ChangeNotifications', 'MoveSessionWindow', 'GrantExtraTime',
  'SoftReset', 'HardReset', 'Revive', 'RotateLink', 'MoveAttemptWindow', 'DeleteTests',
  'StaffQuestionReview', 'StaffLiveUpdates', 'AuditBrowser', 'ColumnPreferences', 'NewAutoInvitations',
  'RequestInvitations', 'DispatchInvitations', 'NewAutoResults', 'RequestResults', 'DispatchResults',
  'BulkActions', 'RequestReports',
] as const;
const version3Actions = [...version2Actions, 'Templates'] as const;
export const featureActions = [...version3Actions, 'ManageParticipantGroups', 'ImportParticipantGroups'] as const;
export type FeatureAction = (typeof featureActions)[number];
export type ReportFormat = 'PDF' | 'XLSX';
export type CapabilityStatus = 'anonymous' | 'loading' | 'ready' | 'unavailable';

interface Viewer {
  readonly subject: string;
  readonly grants: readonly string[];
}

interface CapabilityResponse {
  readonly version: number;
  readonly actions: readonly FeatureAction[];
  readonly reportFormats: readonly ReportFormat[];
}

function valid(response: CapabilityResponse | null, requested: 3 | 4): response is CapabilityResponse {
  // An older API ignores the query parameter. Keep its exact allowlist while hosts roll forward.
  if (response?.version !== 2 && response?.version !== 3 && response?.version !== 4) return false;
  if (response.version > requested || Object.keys(response).length !== 3) return false;
  const allowed: readonly FeatureAction[] = response.version === 2 ? version2Actions
    : response.version === 3 ? version3Actions : featureActions;
  return Array.isArray(response.actions) &&
    response.actions.every((action) => allowed.includes(action)) &&
    ((!response.actions.includes('Templates') && !response.actions.includes('ImportParticipantGroups')) ||
      response.actions.includes('CreateStandalone') || response.actions.includes('CreateSessions')) &&
    new Set(response.actions).size === response.actions.length &&
    Array.isArray(response.reportFormats) &&
    response.reportFormats.every((format) => format === 'PDF' || format === 'XLSX') &&
    new Set(response.reportFormats).size === response.reportFormats.length &&
    response.actions.includes('RequestReports') === (response.reportFormats.length > 0);
}

function staffPage(url: string): boolean {
  return !/^\/(?:ref-test|privacy|cookies)(?:[/?#;]|$)/.test(url);
}

@Service()
export class FeatureCapabilities {
  private readonly http = inject(HttpClient);
  private readonly auth = inject(Auth);
  private readonly permissions = inject(PermissionsService);
  private readonly router = inject(Router);
  private readonly document = inject(DOCUMENT);
  private readonly destroyRef = inject(DestroyRef);
  private readonly staff = signal(staffPage(
    this.router.currentNavigation()?.extractedUrl.toString() ?? this.router.url,
  ));
  private readonly viewer = computed<Viewer | 'loading' | 'anonymous' | 'unavailable'>(() => {
    const state = this.auth.authenticationState().status;
    if (!this.staff() || state === 'unauthenticated') return 'anonymous';
    if (state === 'checking') return 'loading';
    if (state !== 'authenticated') return 'unavailable';
    const user = this.auth.user();
    const grants = this.permissions.permissions();
    if (user === undefined || grants === undefined) return 'loading';
    return user?.sub && grants.length ? { subject: user.sub, grants } : 'unavailable';
  });
  private readonly response = signal<{ viewer: Viewer; data: CapabilityResponse | null } | null>(null);
  private pending?: { viewer: Viewer; cancel: Subject<void>; done: Promise<void> };

  // Match by snapshot identity, not only the subject string. A logout and return to the
  // same account must never revive the previous session's response.
  private readonly current = computed(() => {
    const response = this.response();
    return response?.viewer === this.viewer() ? response.data : undefined;
  });
  readonly status = computed<CapabilityStatus>(() => {
    const viewer = this.viewer();
    if (typeof viewer === 'string') return viewer;
    const data = this.current();
    return data === undefined ? 'loading' : data ? 'ready' : 'unavailable';
  });
  readonly reportFormats = computed<readonly ReportFormat[]>(() => this.current()?.reportFormats ?? []);
  readonly staffUpdatesStopped$ = toObservable(this.current).pipe(
    filter(() => !this.has('StaffLiveUpdates')),
  );

  constructor() {
    toObservable(this.viewer).pipe(takeUntilDestroyed()).subscribe((viewer) => {
      if (this.pending && this.pending.viewer !== viewer) this.pending.cancel.next();
      if (this.response()?.viewer !== viewer) this.response.set(null);
      if (typeof viewer !== 'string' && !this.response()) void this.refresh();
    });

    this.router.events.pipe(takeUntilDestroyed()).subscribe((event) => {
      if (event instanceof NavigationStart) {
        this.staff.set(staffPage(event.url));
        void this.refresh();
      } else if (event instanceof NavigationEnd || event instanceof NavigationCancel || event instanceof NavigationError) {
        this.staff.set(staffPage(this.router.url));
      }
    });

    const window = this.document.defaultView;
    if (!window) return;
    merge(
      timer(30_000, 30_000),
      fromEvent(window, 'focus'),
      fromEvent(window, 'online'),
      fromEvent(this.document, 'visibilitychange'),
    ).pipe(takeUntilDestroyed()).subscribe(() => {
      if (this.document.visibilityState === 'visible') void this.refresh();
    });
    fromEvent(window, 'offline').pipe(takeUntilDestroyed()).subscribe(() => {
      const viewer = this.viewer();
      this.pending?.cancel.next();
      if (typeof viewer !== 'string') this.response.set({ viewer, data: null });
    });
  }

  has(action: FeatureAction): boolean {
    return this.current()?.actions.includes(action) ?? false;
  }

  private request(version: 3 | 4) {
    return this.http.get<CapabilityResponse>('/Account/Capabilities', {
      params: { version },
      headers: { 'Cache-Control': 'no-store', 'ngsw-bypass': 'true' },
      timeout: 10_000,
    }).pipe(map(data => valid(data, version) ? data : null));
  }

  /** Explicit invalidation after a write or refusal supersedes any pre-change request. */
  refresh(invalidate = false): Promise<void> {
    const viewer = this.viewer();
    if (typeof viewer === 'string') return Promise.resolve();
    if (!invalidate && this.pending?.viewer === viewer) return this.pending.done;
    this.pending?.cancel.next();
    if (invalidate) this.response.set(null);
    const cancel = new Subject<void>();
    const done = firstValueFrom(
      this.request(4).pipe(
        catchError((error: unknown) => {
          // A v3 host rejects an unsupported version with an empty 400 before looking up grants.
          const path = '/Account/Capabilities?version=4';
          if (error instanceof HttpErrorResponse && error.status === 400 && !error.redirected &&
              (error.error === null || error.error === '') && viewer === this.viewer() &&
              (error.url === path || error.url === this.document.location.origin + path)) {
            return this.request(3);
          }
          return of(null);
        }),
        catchError(() => of(null)),
        takeUntil(cancel),
        takeUntilDestroyed(this.destroyRef),
      ),
      { defaultValue: null },
    ).then((data) => {
      if (this.pending?.cancel !== cancel) return;
      this.pending = undefined;
      if (!this.destroyRef.destroyed && viewer === this.viewer()) {
        this.response.set({ viewer, data });
      }
    });
    this.pending = { viewer, cancel, done };
    return done;
  }
}
