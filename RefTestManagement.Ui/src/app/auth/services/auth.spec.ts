import { HttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Observable, map, of, Subject, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { RecoveryDestination } from './recovery-destination';
import { Auth } from './auth';

describe('Auth', () => {
  let authenticationResponses: Observable<boolean>[];
  let userResponse: Observable<unknown>;
  let get: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    authenticationResponses = [];
    userResponse = of({ name: 'Referee', sub: 'one' });
    get = vi.fn((url: string) =>
      url === '/Account/IsAuthenticated'
        ? (authenticationResponses.shift() ?? of(false))
        : userResponse.pipe(map(user => ({ user, permissions: [] }))),
    );
    TestBed.configureTestingModule({
      providers: [Auth, { provide: HttpClient, useValue: { get } }],
    });
  });

  afterEach(() => {
    TestBed.resetTestingModule();
  });

  it.each(['initial', 'retry'])('discards an interrupted %s snapshot before it can publish', mode => {
    const old = new Subject<unknown>();
    if (mode === 'retry') authenticationResponses.push(throwError(() => new Error()));
    authenticationResponses.push(of(true), of(true));
    userResponse = old;
    const auth = TestBed.inject(Auth);
    if (mode === 'retry') auth.retryAuthenticationCheck();
    expect(old.observed).toBe(true);
    window.dispatchEvent(new Event('pagehide'));
    expect(old.observed).toBe(false);
    old.next({ sub: 'one', name: 'Earlier' });
    expect(auth.user()).toBeNull();
    userResponse = of({ sub: 'two', name: 'Current' });
    window.dispatchEvent(Object.assign(new Event('pageshow'), { persisted: true }));
    document.dispatchEvent(new Event('visibilitychange'));
    old.error(new Error());
    expect(auth.user()?.sub).toBe('two');
    expect(get).toHaveBeenCalledTimes(mode === 'retry' ? 5 : 4);
  });

  it('waits for visibility on a hidden first visit and cancels an interrupted first read', () => {
    const hidden = vi.spyOn(document, 'hidden', 'get').mockReturnValue(true);
    try {
      const first = new Subject<boolean>();
      authenticationResponses.push(first, of(false));
      const auth = TestBed.inject(Auth);
      expect(get).not.toHaveBeenCalled();
      for (const value of [false, true, false]) {
        hidden.mockReturnValue(value);
        document.dispatchEvent(new Event('visibilitychange'));
      }
      first.next(true);
      expect(get).toHaveBeenCalledTimes(2);
      expect(auth.authenticationState().status).toBe('unauthenticated');
    } finally {
      hidden.mockRestore();
    }
  });

  it('rechecks every public-page return even after a successful refresh', () => {
    authenticationResponses.push(of(true));
    const auth = TestBed.inject(Auth);
    auth.detachOrganizer();
    for (const count of [3, 4]) {
      window.dispatchEvent(new Event('pagehide'));
      expect(auth.authenticationState().status).toBe('checking');
      expect(auth.user()).toBeNull();
      const show = Object.assign(new Event('pageshow'), { persisted: true });
      window.dispatchEvent(show);
      document.dispatchEvent(new Event('visibilitychange'));
      expect(get).toHaveBeenCalledTimes(count);
      expect(auth.authenticationState().status).toBe('authenticated');
    }
  });

  it('bounds a stalled authentication check and ignores its late success', async () => {
    vi.useFakeTimers();
    try {
      const stalled = new Subject<boolean>();
      authenticationResponses.push(stalled);
      const auth = TestBed.inject(Auth);
      await vi.advanceTimersByTimeAsync(10_000);
      expect(auth.authenticationState().status).toBe('error');
      stalled.next(true);
      expect(auth.authenticationState().status).toBe('error');
    } finally {
      vi.useRealTimers();
    }
  });

  it('reports a pending check and authenticated success', () => {
    const response = new Subject<boolean>();
    authenticationResponses.push(response);
    const auth = TestBed.inject(Auth);

    expect(auth.authenticationState()).toEqual({ status: 'checking' });
    expect(auth.isAuthenticated()).toBeUndefined();

    response.next(true);
    response.complete();

    expect(auth.authenticationState()).toMatchObject({ status: 'authenticated' });
    expect(auth.isAuthenticated()).toBe(true);
    expect(auth.user()).toEqual({ name: 'Referee', sub: 'one' });
  });

  it('distinguishes an unauthenticated response from a failed check', () => {
    authenticationResponses.push(of(false));
    const auth = TestBed.inject(Auth);

    expect(auth.authenticationState()).toEqual({ status: 'unauthenticated' });
    expect(auth.isAuthenticated()).toBe(false);
    expect(auth.user()).toBeNull();
    expect(get).toHaveBeenCalledTimes(1);
  });

  it('recovers from a failed check only after an explicit retry', () => {
    const retryResponse = new Subject<boolean>();
    authenticationResponses.push(throwError(() => new Error('unavailable')), retryResponse);
    const auth = TestBed.inject(Auth);

    expect(auth.authenticationState()).toEqual({ status: 'error' });
    expect(auth.isAuthenticated()).toBeUndefined();
    expect(auth.user()).toBeNull();
    expect(get).toHaveBeenCalledTimes(1);

    auth.retryAuthenticationCheck();

    expect(auth.authenticationState()).toEqual({ status: 'checking' });
    expect(get).toHaveBeenCalledTimes(2);

    retryResponse.next(true);
    retryResponse.complete();

    expect(auth.authenticationState()).toMatchObject({ status: 'authenticated' });
    expect(auth.isAuthenticated()).toBe(true);
    expect(auth.user()).toEqual({ name: 'Referee', sub: 'one' });
  });

  it('requires a valid identity before granting access', () => {
    authenticationResponses.push(of(true));
    userResponse = throwError(() => new Error('user unavailable'));
    const auth = TestBed.inject(Auth);

    expect(auth.authenticationState()).toEqual({ status: 'error' });
    expect(auth.isAuthenticated()).toBeUndefined();
    expect(auth.user()).toBeNull();
  });

  it.each(['Session'])('shares one deadline across auth and %s', async endpoint => {
    vi.useFakeTimers();
    try {
      const first = new Subject<boolean>();
      const stalled = new Subject<unknown>();
      get.mockImplementation((url: string) => {
        if (url.endsWith('IsAuthenticated')) return first;
        if (url.endsWith(endpoint)) return stalled;
        return url.endsWith('User') ? userResponse : of([]);
      });
      const auth = TestBed.inject(Auth);
      await vi.advanceTimersByTimeAsync(8000);
      first.next(true);
      await vi.advanceTimersByTimeAsync(2000);
      expect(auth.authenticationState().status).toBe('error');
      expect(stalled.observed).toBe(false);
      auth.retryAuthenticationCheck();
      auth.retryAuthenticationCheck();
      expect(get).toHaveBeenCalledTimes(3);
    } finally { vi.useRealTimers(); }
  });

  it.each([[401, 'unauthenticated'], [403, 'denied'], [503, 'error']] as const)(
    'handles HTTP %s', (status, expected) => {
      authenticationResponses.push(throwError(() => ({ status })));
      expect(TestBed.inject(Auth).authenticationState().status).toBe(expected);
    });

  it('clears a pending destination when a refresh fails and another identity retries', () => {
    authenticationResponses.push(of(true), of(true));
    const auth = TestBed.inject(Auth);
    const recovery = TestBed.inject(RecoveryDestination);
    userResponse = throwError(() => new Error('unavailable'));
    auth.refreshPermissions();
    expect(auth.user()).toBeNull();
    recovery.remember('/audit-logs');
    userResponse = of({ name: 'Other', sub: 'two' });
    auth.retryAuthenticationCheck();
    expect(auth.user()?.sub).toBe('two');
    expect(recovery.destination()).toBeNull();
  });

  it('coalesces keyboard retries and timer ticks and resumes one refresh stream', () => {
    const checking = new Subject<boolean>();
    authenticationResponses.push(of(true), checking);
    const auth = TestBed.inject(Auth);
    userResponse = throwError(() => ({ status: 503 }));
    auth.refreshPermissions();
    auth.retryAuthenticationCheck();
    auth.retryAuthenticationCheck();
    auth.refreshPermissions();
    expect(get).toHaveBeenCalledTimes(4);
    userResponse = of({ name: 'Referee', sub: 'one' });
    checking.next(true);
    checking.complete();
    auth.refreshPermissions();
    expect(get).toHaveBeenCalledTimes(6);
    expect(auth.user()?.sub).toBe('one');
  });

  it.each(['success', 'failure'])('ignores a retired poll %s and coalesces ticks during restore', outcome => {
    authenticationResponses.push(of(true));
    const auth = TestBed.inject(Auth);
    const old = new Subject<unknown>();
    userResponse = old;
    auth.refreshPermissions();
    auth.suspendOrganizer();
    expect(old.observed).toBe(false);
    auth.refreshPermissions();
    const current = new Subject<unknown>();
    userResponse = current;
    const reveal = vi.fn();
    auth.restoreOrganizer(reveal);
    auth.refreshPermissions();
    expect(get).toHaveBeenCalledTimes(4);
    if (outcome === 'success') old.next({ sub: 'other', name: 'Old' });
    else old.error({ status: 401 });
    expect(auth.user()).toBeNull();
    expect(reveal).not.toHaveBeenCalled();
    current.next({ sub: 'one', name: 'Current' });
    current.complete();
    expect(reveal).toHaveBeenCalledTimes(1);
    expect(auth.user()?.name).toBe('Current');
    userResponse = of({ sub: 'one', name: 'Updated' });
    auth.refreshPermissions();
    expect(auth.user()?.name).toBe('Updated');
    expect(reveal).toHaveBeenCalledTimes(1);
  });

  it('cancels the old deadline and limits the fresh check to ten seconds', async () => {
    vi.useFakeTimers();
    try {
      authenticationResponses.push(of(true), of(true));
      const auth = TestBed.inject(Auth);
      userResponse = new Subject();
      auth.refreshPermissions();
      await vi.advanceTimersByTimeAsync(9000);
      auth.suspendOrganizer();
      const current = new Subject<unknown>();
      const reveal = vi.fn();
      userResponse = current;
      auth.restoreOrganizer(reveal);
      await vi.advanceTimersByTimeAsync(9999);
      expect(auth.authenticationState().status).toBe('checking');
      await vi.advanceTimersByTimeAsync(1);
      expect(auth.authenticationState().status).toBe('error');
      expect(current.observed).toBe(false);
      current.next({ sub: 'one', name: 'Late' });
      expect(reveal).not.toHaveBeenCalled();
      auth.refreshPermissions();
      expect(get).toHaveBeenCalledTimes(4);
      userResponse = of({ sub: 'one', name: 'New' });
      auth.retryAuthenticationCheck();
      expect(auth.user()?.name).toBe('New');
    } finally { vi.useRealTimers(); }
  });

  it.each([[401, 'unauthenticated'], [403, 'denied'], [503, 'error']] as const)(
    'does not reveal a suspended organizer after HTTP %s', (status, expected) => {
      authenticationResponses.push(of(true));
      const auth = TestBed.inject(Auth);
      const reveal = vi.fn();
      auth.suspendOrganizer();
      userResponse = throwError(() => ({ status }));
      auth.restoreOrganizer(reveal);
      expect(reveal).not.toHaveBeenCalled();
      expect(auth.authenticationState().status).toBe(expected);
      expect(auth.user()).toBeNull();
    });

  it('cancels the pending restore before logging out', () => {
    authenticationResponses.push(of(true));
    const auth = TestBed.inject(Auth);
    const current = new Subject<unknown>();
    userResponse = current;
    const reveal = vi.fn();
    auth.suspendOrganizer();
    auth.restoreOrganizer(reveal);
    const location = { href: '' };
    vi.stubGlobal('window', { location });
    try {
      auth.logout();
    } finally { vi.unstubAllGlobals(); }
    expect(location.href).toContain('/Account/Logout');
    expect(current.observed).toBe(false);
    current.next({ sub: 'one', name: 'Late' });
    expect(reveal).not.toHaveBeenCalled();
  });

  it('starts login once if the retry discovers that the session expired', () => {
    authenticationResponses.push(throwError(() => ({ status: 503 })), of(false));
    const auth = TestBed.inject(Auth);
    const login = vi.spyOn(auth, 'login').mockImplementation(() => {});
    TestBed.inject(RecoveryDestination).remember('/audit-logs?discard');
    auth.retryAuthenticationCheck();
    expect(login).toHaveBeenCalledExactlyOnceWith('/audit-logs', true);
  });

  it('does not trust an HTTP 200 response with a non-boolean body', () => {
    authenticationResponses.push(of('false' as unknown as boolean));
    const auth = TestBed.inject(Auth);
    expect(auth.authenticationState()).toEqual({ status: 'error' });
    expect(get).toHaveBeenCalledTimes(1);
  });
});

it.each(['accepted', 'superseded', 'manual', 'lost', 'old server', 'denied'])(
  'keeps sign-in independent of a %s return completion', mode => {
    const result = new Subject<{ accepted: boolean }>();
    const post = vi.fn((url: string) => result);
    const cancel = vi.fn((_url: string, _options: RequestInit) => Promise.resolve({ ok: true }));
    vi.stubGlobal('fetch', cancel);
    const get = vi.fn((url: string) => url.endsWith('/IsAuthenticated') ? of(true) : of({
      user: { sub: 'one', name: 'Organizer' },
      permissions: mode === 'denied' ? [] : ['ref-tests:view-list'],
      returnReference: 'next',
      returnCancellation: mode === 'old server' ? undefined : 'next-cancellation',
      sameOrganizer: true,
    }));
    TestBed.configureTestingModule({ providers: [Auth, { provide: HttpClient, useValue: { get, post } }] });
    const recovery = TestBed.inject(RecoveryDestination);
    const original = window.location.href;
    try {
      const landing = recovery.prepareReturn(window, '/ref-tests', { reference: 'issued', cancellation: 'cancel-issued' });
      window.history.replaceState(null, '', landing);
      const auth = TestBed.inject(Auth);
      if (mode === 'superseded') recovery.prepareReturn(window, '/audit-logs', { reference: 'newer', cancellation: 'cancel-newer' });
      if (mode === 'manual') window.history.replaceState(null, '', '/');
      if (mode === 'lost') result.error(new TypeError());
      else result.next({ accepted: true });
      expect(auth.isAuthenticated()).toBe(true);
      const claims = post.mock.calls.filter(([url]) => url.endsWith('/CompleteReturn'));
      const cancellations = cancel.mock.calls.filter(([url]) => url.endsWith('/CancelReturn'));
      expect(claims).toHaveLength(['denied', 'old server'].includes(mode) ? 0 : 1);
      expect(cancellations).toHaveLength(mode === 'accepted' ? 0 : 1);
      if (mode === 'superseded') {
        expect(cancellations[0][1]).toMatchObject({ headers: { 'X-Organizer-Cancellation': 'cancel-issued' } });
        expect(window.sessionStorage.getItem('organizer-return')).toContain('cancel-newer');
      }
      expect(recovery.destination()?.toString()).toBe(mode === 'accepted' ? '/ref-tests' : undefined);
    } finally {
      recovery.cancelReturn(window);
      window.history.replaceState(null, '', original);
      TestBed.resetTestingModule();
      vi.unstubAllGlobals();
    }
  });
