import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { computed, DestroyRef, DOCUMENT, inject, Service, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { NavigationCancel, NavigationEnd, NavigationError, NavigationStart, Router } from '@angular/router';
import { catchError, filter, firstValueFrom, map, of, Subject, takeUntil, tap, timer } from 'rxjs';
import { Auth } from '../auth/services/auth';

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
  private readonly session = inject(Auth).session;
  private readonly router = inject(Router);
  private readonly document = inject(DOCUMENT);
  private readonly destroyRef = inject(DestroyRef);
  private readonly staff = signal(staffPage(
    this.router.currentNavigation()?.extractedUrl.toString() ?? this.router.url,
  ));
  private readonly viewer = computed<Viewer | 'loading' | 'anonymous' | 'unavailable'>(() => {
    if (!this.staff()) return 'anonymous';
    // Keep the projection for a mounted, locked draft during identity checks. The
    // coordinator blocks use until it has reverified the owner and refreshed access.
    const viewer = this.session?.viewer();
    if (viewer) {
      const { user, grants } = viewer;
      return user.sub && grants.length ? { subject: user.sub, grants } : 'unavailable';
    }
    const phase = this.session?.phase();
    if (phase === 'anonymous' || phase === 'retired') return 'anonymous';
    return phase === 'checking' ? 'loading' : 'unavailable';
  }, {
    // StaffSession retains the same grant reference on a profile-only refresh.
    // A new sign-in retires this document even if the subject and grants match.
    equal: (a, b) => a === b || (typeof a !== 'string' && typeof b !== 'string' &&
      a.subject === b.subject && a.grants === b.grants),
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
    if (!this.session) return;
    this.destroyRef.onDestroy(this.session.onSuspend(() => this.cancelPending()));
    this.destroyRef.onDestroy(this.session.onVerified(() => {
      // A poll begun before the new check cannot establish current access.
      this.cancelPending();
      return this.load(false);
    }));

    const active = computed(() => ({ viewer: this.viewer(), ready: this.session.phase() === 'ready' }));
    toObservable(active).pipe(takeUntilDestroyed()).subscribe(({ viewer, ready }) => {
      if (this.pending && this.pending.viewer !== viewer) this.cancelPending();
      if (this.response()?.viewer !== viewer) this.response.set(null);
      if (ready && typeof viewer !== 'string' && !this.response()) void this.refresh();
    });

    this.router.events.pipe(takeUntilDestroyed()).subscribe((event) => {
      if (event instanceof NavigationStart) {
        this.staff.set(staffPage(event.url));
        void this.refresh();
      } else if (event instanceof NavigationEnd || event instanceof NavigationCancel || event instanceof NavigationError) {
        this.staff.set(staffPage(this.router.url));
      }
    });

    // Focus, visibility and connectivity changes first require a fresh identity check.
    if (this.document.defaultView) {
      timer(30_000, 30_000).pipe(takeUntilDestroyed()).subscribe(() => {
        if (this.document.visibilityState === 'visible') void this.refresh();
      });
    }
  }

  has(action: FeatureAction): boolean {
    return this.current()?.actions.includes(action) ?? false;
  }

  private cancelPending(): void {
    const pending = this.pending;
    this.pending = undefined;
    pending?.cancel.next();
  }

  private request(version: 3 | 4) {
    return this.http.get<CapabilityResponse>('/Account/Capabilities', {
      params: { version },
      headers: this.session.headers(),
      timeout: 10_000,
    }).pipe(
      tap({ error: (error: unknown) => this.session.refused(error) }),
      map(data => valid(data, version) ? data : null),
    );
  }

  /** Explicit invalidation after a write or refusal supersedes any pre-change request. */
  refresh(invalidate = false): Promise<void> {
    if (this.session?.phase() !== 'ready') return Promise.resolve();
    return this.load(invalidate);
  }

  private load(invalidate: boolean): Promise<void> {
    const viewer = this.viewer();
    if (typeof viewer === 'string') return Promise.resolve();
    if (!invalidate && this.pending?.viewer === viewer) return this.pending.done;
    this.cancelPending();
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
