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

  it('starts login once if the retry discovers that the session expired', () => {
    authenticationResponses.push(throwError(() => ({ status: 503 })), of(false));
    const auth = TestBed.inject(Auth);
    const login = vi.spyOn(auth, 'login').mockImplementation(() => {});
    TestBed.inject(RecoveryDestination).remember('/audit-logs?discard');
    auth.retryAuthenticationCheck();
    expect(login).toHaveBeenCalledExactlyOnceWith('/audit-logs');
  });

  it('does not trust an HTTP 200 response with a non-boolean body', () => {
    authenticationResponses.push(of('false' as unknown as boolean));
    const auth = TestBed.inject(Auth);
    expect(auth.authenticationState()).toEqual({ status: 'error' });
    expect(get).toHaveBeenCalledTimes(1);
  });
});
