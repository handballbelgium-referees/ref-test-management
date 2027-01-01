import { TestBed } from '@angular/core/testing';
import { ActivatedRouteSnapshot, Navigation, provideRouter, Router, RouterStateSnapshot, UrlTree } from '@angular/router';
import { firstValueFrom, Observable, Subject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { authGuard } from './auth-guard';
import { Auth } from '../services/auth';

type AuthenticationState =
  | { status: 'checking' }
  | { status: 'authenticated' }
  | { status: 'unauthenticated' }
  | { status: 'error' };

describe('authGuard', () => {
  let authenticationState$: Subject<AuthenticationState>;
  let login: ReturnType<typeof vi.fn>;
  const session = { phase: vi.fn(), fresh: vi.fn(), verify: vi.fn() };

  beforeEach(() => {
    authenticationState$ = new Subject<AuthenticationState>();
    login = vi.fn();
    session.phase.mockReturnValue('ready');
    session.fresh.mockReturnValue(true);
    session.verify.mockReset().mockResolvedValue(true);
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: Auth, useValue: { authenticationState$, login, session } },
      ],
    });
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  function runGuard(): Observable<boolean | UrlTree> {
    return TestBed.runInInjectionContext(
      () =>
        authGuard(
          {} as ActivatedRouteSnapshot,
          { url: '/protected' } as RouterStateSnapshot,
        ) as Observable<boolean | UrlTree>,
    );
  }

  it('allows access after authentication succeeds', async () => {
    const result = firstValueFrom(runGuard());
    authenticationState$.next({ status: 'checking' });
    authenticationState$.next({ status: 'authenticated' });

    await expect(result).resolves.toBe(true);
    expect(login).not.toHaveBeenCalled();
  });

  it('starts login only after the check confirms the user is unauthenticated', async () => {
    session.phase.mockReturnValue('anonymous');
    const result = firstValueFrom(runGuard());
    authenticationState$.next({ status: 'unauthenticated' });

    await expect(result).resolves.toBe(false);
    expect(login).toHaveBeenCalledOnce();
  });

  it('joins a pending startup check for the parent and child without a second request', async () => {
    const router = TestBed.inject(Router);
    vi.spyOn(router, 'currentNavigation').mockReturnValue({ id: 1 } as Navigation);
    session.phase.mockReturnValue('checking');
    const parent = firstValueFrom(runGuard());
    authenticationState$.next({ status: 'checking' });
    session.phase.mockReturnValue('ready');
    authenticationState$.next({ status: 'authenticated' });
    expect(await parent).toBe(true);
    const child = firstValueFrom(runGuard());
    authenticationState$.next({ status: 'authenticated' });
    expect(await child).toBe(true);
    expect(session.verify).not.toHaveBeenCalled();
  });

  it('does not trust fresh cached access if the new navigation check fails', async () => {
    const router = TestBed.inject(Router);
    vi.spyOn(router, 'currentNavigation').mockReturnValue({ id: 2 } as Navigation);
    session.verify.mockResolvedValue(false);
    const result = firstValueFrom(runGuard());
    authenticationState$.next({ status: 'authenticated' });
    expect(router.serializeUrl(await result as UrlTree)).toBe('/');
    expect(session.verify).toHaveBeenCalledOnce();
    expect(login).not.toHaveBeenCalled();
  });

  it.each(['unauthenticated', 'authenticated'] as const)(
    'redirects a retired document home without login even on a replayed %s status', async status => {
      session.phase.mockReturnValue('retired');
      session.fresh.mockReturnValue(false);
      const result = firstValueFrom(runGuard());
      authenticationState$.next({ status });
      expect(TestBed.inject(Router).serializeUrl(await result as UrlTree)).toBe('/');
      expect(login).not.toHaveBeenCalled();
    },
  );

  it('waits for a fresh result when a timer ran late', async () => {
    session.phase.mockReturnValue('checking');
    session.fresh.mockReturnValue(false);
    const result = vi.fn();
    const subscription = runGuard().subscribe(result);
    authenticationState$.next({ status: 'authenticated' });
    expect(result).not.toHaveBeenCalled();
    session.phase.mockReturnValue('ready');
    session.fresh.mockReturnValue(true);
    authenticationState$.next({ status: 'authenticated' });
    expect(result).toHaveBeenCalledWith(true);
    expect(subscription.closed).toBe(true);
  });

  it('does not hang navigation if a suspended check never resolves', async () => {
    vi.useFakeTimers();
    const result = firstValueFrom(runGuard());
    authenticationState$.next({ status: 'checking' });
    await vi.advanceTimersByTimeAsync(15_000);
    expect(TestBed.inject(Router).serializeUrl(await result as UrlTree)).toBe('/');
    expect(login).not.toHaveBeenCalled();
  });

  it('fails closed and returns to the recovery page after a check failure', async () => {
    const result = firstValueFrom(runGuard());
    authenticationState$.next({ status: 'checking' });
    authenticationState$.next({ status: 'error' });

    const guardResult = await result;
    expect(guardResult).toBeInstanceOf(UrlTree);
    expect(TestBed.inject(Router).serializeUrl(guardResult as UrlTree)).toBe('/');
    expect(login).not.toHaveBeenCalled();
  });
});
