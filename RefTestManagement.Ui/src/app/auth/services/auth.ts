import { HttpClient } from '@angular/common/http';
import { DOCUMENT } from '@angular/common';
import { computed, inject, Service, Signal } from '@angular/core';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import { NavigationEnd, NavigationStart, Router } from '@angular/router';
import {
  catchError, EMPTY, exhaustMap, filter, finalize, fromEvent, map, merge, of, shareReplay, startWith, Subject, switchMap, take, tap, timeout, timer,
} from 'rxjs';
import { Permissions } from '../models/permissions';
import { grantsAccess, OrganizerSession } from './organizer-session';
import { User } from '../models/user';
import { OrganizerReturnProofs, RecoveryDestination } from './recovery-destination';

type AuthenticationState =
  | { status: 'checking' | 'unauthenticated' | 'error' | 'denied' }
  | { status: 'authenticated'; user: User; permissions: string[] };

const checkBudget = 10_000;

@Service()
export class Auth {
  private readonly http = inject(HttpClient);
  private readonly recovery = inject(RecoveryDestination);
  private readonly retry = new Subject<void>();
  private readonly refresh = new Subject<void>();
  private readonly lifecycle = new Subject<'suspended' | 'active' | 'restore'>();
  private readonly session = inject(OrganizerSession);
  private subject?: string;
  private reveal?: () => void;
  private readonly document = inject(DOCUMENT);
  private continuity?: OrganizerReturnProofs;
  private returning = this.recovery.takeReturn(this.document.defaultView);
  private suspended = this.document.hidden;
  private changedOwner = false;

  constructor() {
    inject(Router).events.pipe(
      filter(event => event instanceof NavigationStart || event instanceof NavigationEnd), takeUntilDestroyed(),
    ).subscribe(event => this.recovery.cancelObsoleteReturn(this.document.defaultView, event.url));

    // Mounted views own their hide/reveal callbacks. Between views, keep the same
    // lifecycle even when navigation to a public page preceded the suspension.
    const transition = (hidden: boolean) => {
      if (this.session.mounted || hidden === this.suspended) return;
      const status = this.authenticationState().status;
      if (status !== 'authenticated' && status !== 'checking') return;
      if (hidden) this.suspendOrganizer();
      else this.restoreOrganizer();
    };
    fromEvent(this.document, 'visibilitychange').pipe(takeUntilDestroyed()).subscribe(() =>
      transition(this.document.hidden));
    const win = this.document.defaultView;
    if (win) {
      fromEvent(win, 'pagehide').pipe(takeUntilDestroyed()).subscribe(() => {
        // Navigation can unload the callback before its session or completion request settles.
        // Leave an outbound sign-in's stored proof alone until it returns.
        this.recovery.cancelActiveReturn();
        transition(true);
      });
      fromEvent<PageTransitionEvent>(win, 'pageshow').pipe(takeUntilDestroyed()).subscribe(event => {
        if (event.persisted && !this.document.hidden) transition(false);
      });
    }
    this.authenticationState = toSignal(this.authenticationState$, { requireSync: true });
  }

  acceptsNavigation(history: boolean): boolean {
    if (history && this.changedOwner) return false;
    this.changedOwner = false;
    return true;
  }

  private snapshot() {
    return this.http.get<{ user: User; permissions: string[]; returnReference?: string; returnCancellation?: string }>(
      '/Account/Session',
    ).pipe(
      map(({ user, permissions, returnReference, returnCancellation }): AuthenticationState => {
        if (typeof user?.sub !== 'string' || !user.sub.trim() || typeof user.name !== 'string' ||
            !Array.isArray(permissions) || !permissions.every(value => typeof value === 'string')) {
          throw new Error('Invalid account response');
        }
        if (this.subject && this.subject !== user.sub) {
          this.changedOwner = true;
          this.recovery.clear();
        }
        this.continuity = typeof returnReference === 'string' && !!returnReference &&
          typeof returnCancellation === 'string' && !!returnCancellation
          ? { reference: returnReference, cancellation: returnCancellation } : undefined;
        this.session.update(user.sub, permissions);
        this.subject = user.sub;
        return { status: 'authenticated', user, permissions };
      }),
    );
  }

  private completeReturn(state: AuthenticationState) {
    const returning = this.returning;
    this.returning = undefined;
    if (!returning) return of(state);
    if (state.status !== 'authenticated' || !this.continuity || !returning.current()) {
      returning.cancel();
      return of(state);
    }
    const required = {
      audit: [Permissions.AuditLogs.View],
      list: [Permissions.RefTests.ViewList],
      create: [Permissions.RefTests.Create],
      details: [Permissions.RefTests.ViewDetail],
      questions: [Permissions.RefTests.ViewDetail, Permissions.RefTests.ViewDetailQuestions],
    }[returning.target];
    if (!required.every(permission => grantsAccess(state.permissions, permission))) {
      returning.cancel();
      return of(state);
    }
    const reference = this.continuity;
    // A lost completion ends on Home, without failing ordinary sign-in.
    return this.http.post<{ accepted: boolean }>('/Account/CompleteReturn', null, {
      headers: {
        'X-Organizer-Return-Protocol': '3',
        'X-Organizer-Return': returning.evidence,
        'X-Organizer-Target': returning.target,
      },
    }).pipe(
      timeout(3000),
      map(result => {
        if (result?.accepted === true && returning.current() &&
            this.subject === state.user.sub && this.continuity === reference && !this.suspended) {
          returning.finish();
          this.recovery.remember(returning.path);
        }
        return state;
      }),
      catchError(() => of(state)),
      finalize(() => returning.cancel()),
    );
  }

  // Suspension cancels the HTTP subscription and its deadline before a stale snapshot
  // can update the session. Only ordinary ticks within the same cycle are coalesced.
  private readonly checks = this.lifecycle.pipe(
    startWith('active' as const),
    switchMap(mode => {
      if (mode === 'suspended') return of<AuthenticationState>({ status: 'checking' });
      // A public page need not instantiate PermissionsService. One clock belongs
      // to this active session and stops with it, including during suspension.
      const ticks = merge(this.refresh, timer(60_000, 60_000));
      const requests = mode === 'active' ? ticks : ticks.pipe(startWith(mode));
      return requests.pipe(
        exhaustMap(restore => this.snapshot().pipe(
          timeout(checkBudget),
          tap(() => {
            if (restore === 'restore') this.reveal?.();
            this.reveal = undefined;
          }),
        )),
      );
    }),
  );

  // Identity and grants form one snapshot. Neither can survive a failed check.
  readonly authenticationState$ = this.retry.pipe(
    startWith(undefined),
    switchMap(() => this.lifecycle.pipe(
      // A public tab can be hidden before it has an identity. Cancel both initial
      // reads together and start a fresh deadline only when the tab is visible.
      startWith(this.suspended ? 'suspended' : 'active'),
      switchMap(mode => mode === 'suspended' ? EMPTY : this.http.get<boolean>('/Account/IsAuthenticated').pipe(
        switchMap(value => {
          if (typeof value !== 'boolean') throw new Error('Invalid authentication response');
          return value ? this.snapshot() : of<AuthenticationState>({ status: 'unauthenticated' });
        }),
        timeout(checkBudget),
        switchMap(state => this.completeReturn(state)),
      )),
      take(1),
      switchMap(initial => initial.status !== 'authenticated' ? of(initial) :
        this.checks.pipe(startWith(initial))),
      catchError(error => of<AuthenticationState>({
        status: error?.status === 401 ? 'unauthenticated' : error?.status === 403 ? 'denied' : 'error',
      })),
      tap(state => {
        if (state.status === 'checking') return;
        if (state.status !== 'authenticated') {
          this.returning?.cancel();
          this.returning = undefined;
          this.reveal = undefined;
          this.session.update(undefined, [], state.status === 'error');
        }
        if (state.status === 'denied' || state.status === 'unauthenticated') {
          this.subject = undefined;
          const destination = this.recovery.destination();
          this.recovery.clear();
          this.returning = undefined;
          if (state.status === 'unauthenticated' && destination) this.login(destination.toString(), true);
          this.continuity = undefined;
        }
      }),
      startWith<AuthenticationState>({ status: 'checking' }),
    )),
    shareReplay({ bufferSize: 1, refCount: true }),
  );

  readonly authenticationState: Signal<AuthenticationState>;
  readonly isAuthenticated = computed(() => {
    const { status } = this.authenticationState();
    return status === 'checking' || status === 'error' ? undefined : status === 'authenticated';
  });
  readonly user = computed(() => {
    const state = this.authenticationState();
    return state.status === 'authenticated' ? state.user : null;
  });

  suspendOrganizer(): void {
    this.suspended = true;
    this.reveal = undefined;
    this.lifecycle.next('suspended');
  }

  restoreOrganizer(reveal?: () => void): void {
    this.suspended = false;
    this.reveal = reveal;
    this.lifecycle.next('restore');
  }

  detachOrganizer(): void {
    this.reveal = undefined;
    if (this.authenticationState().status !== 'checking') return;
    this.session.discardView();
    this.recovery.clear();
    if (this.suspended && !this.document.hidden) this.restoreOrganizer();
  }

  refreshPermissions(): void {
    this.refresh.next();
  }

  retryAuthenticationCheck(): void {
    if (this.authenticationState().status !== 'error') return;
    this.suspended = this.document.hidden;
    this.retry.next();
  }

  cancelRecovery(): void {
    this.recovery.cancelReturn(this.document.defaultView);
    this.recovery.clear();
  }

  login(path = window.location.pathname, recovering = false): void {
    const safePath = recovering ? this.recovery.prepareReturn(window, path, this.continuity)
      : this.recovery.parse(path)?.toString() ?? '/';
    if (recovering) this.continuity = undefined;
    else this.recovery.cancelReturn(window);
    this.recovery.clear();
    const returnUrl = window.location.hostname === 'localhost' && window.location.port === '4200'
      ? window.location.origin + safePath : safePath;
    window.location.href = '/Account/Login?returnUrl=' + encodeURIComponent(returnUrl);
  }

  logout(): void {
    this.continuity = undefined;
    this.returning = undefined;
    this.recovery.cancelReturn(window);
    this.suspendOrganizer();
    this.session.update();
    this.recovery.clear();
    window.location.href = '/Account/Logout?returnUrl=' + encodeURIComponent('/');
  }
}
