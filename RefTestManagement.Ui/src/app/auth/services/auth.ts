import { HttpClient } from '@angular/common/http';
import { computed, inject, Service } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import {
  catchError, exhaustMap, map, of, shareReplay, startWith, Subject, switchMap, tap, timeout,
} from 'rxjs';
import { OrganizerSession } from './organizer-session';
import { User } from '../models/user';
import { RecoveryDestination } from './recovery-destination';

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
  private readonly session = inject(OrganizerSession);
  private subject?: string;

  private snapshot() {
    return this.http.get<{ user: User; permissions: string[] }>('/Account/Session').pipe(
      map(({ user, permissions }): AuthenticationState => {
        if (typeof user?.sub !== 'string' || !user.sub.trim() || typeof user.name !== 'string' ||
            !Array.isArray(permissions) || !permissions.every(value => typeof value === 'string')) {
          throw new Error('Invalid account response');
        }
        if (this.subject && this.subject !== user.sub) this.recovery.clear();
        this.session.update(user.sub, permissions);
        this.subject = user.sub;
        return { status: 'authenticated', user, permissions };
      }),
    );
  }

  // Identity and grants form one snapshot. Neither can survive a failed check.
  readonly authenticationState$ = this.retry.pipe(
    startWith(undefined),
    switchMap(() => this.http.get<boolean>('/Account/IsAuthenticated').pipe(
      switchMap(value => {
        if (typeof value !== 'boolean') throw new Error('Invalid authentication response');
        return value ? this.snapshot() : of<AuthenticationState>({ status: 'unauthenticated' });
      }),
      // Include the initial identity and permission reads in the same deadline.
      timeout(checkBudget),
      switchMap(initial => initial.status !== 'authenticated' ? of(initial) : this.refresh.pipe(
        exhaustMap(() => this.snapshot().pipe(timeout(checkBudget))),
        startWith(initial),
      )),
      catchError(error => of<AuthenticationState>({
        status: error?.status === 401 ? 'unauthenticated' : error?.status === 403 ? 'denied' : 'error',
      })),
      tap(state => {
        if (state.status !== 'authenticated') this.session.update(undefined, [], state.status === 'error');
        if (state.status === 'denied' || state.status === 'unauthenticated') {
          this.subject = undefined;
          const destination = this.recovery.destination();
          this.recovery.clear();
          if (state.status === 'unauthenticated' && destination) this.login(destination.toString());
        }
      }),
      startWith<AuthenticationState>({ status: 'checking' }),
    )),
    shareReplay({ bufferSize: 1, refCount: true }),
  );

  readonly authenticationState = toSignal(this.authenticationState$, { requireSync: true });
  readonly isAuthenticated = computed(() => {
    const { status } = this.authenticationState();
    return status === 'checking' || status === 'error' ? undefined : status === 'authenticated';
  });
  readonly user = computed(() => {
    const state = this.authenticationState();
    return state.status === 'authenticated' ? state.user : null;
  });

  refreshPermissions(): void {
    this.refresh.next();
  }

  retryAuthenticationCheck(): void {
    if (this.authenticationState().status !== 'error') return;
    this.retry.next();
  }

  login(path = window.location.pathname): void {
    const safePath = this.recovery.parse(path)?.toString() ?? '/';
    this.recovery.clear();
    const returnUrl = window.location.hostname === 'localhost' && window.location.port === '4200'
      ? window.location.origin + safePath : safePath;
    window.location.href = '/Account/Login?returnUrl=' + encodeURIComponent(returnUrl);
  }

  logout(): void {
    this.session.update();
    this.recovery.clear();
    window.location.href = '/Account/Logout?returnUrl=' + encodeURIComponent('/');
  }
}
