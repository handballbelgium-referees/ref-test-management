import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Auth } from './auth';
import { PermissionsService } from './permissions';

describe('Auth', () => {
  const marker = 'A'.repeat(64);
  const user = { sub: 'a', name: 'A', email: null, picture: null };
  let auth: Auth;
  let http: HttpTestingController;

  beforeEach(() => {
    vi.useFakeTimers();
    vi.stubGlobal('BroadcastChannel', undefined);
    vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible');
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    auth = TestBed.inject(Auth);
  });

  afterEach(() => {
    http.verify();
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  async function probe() {
    const session = http.expectOne('/Account/Session');
    session.flush({ version: 1, marker });
    await vi.advanceTimersByTimeAsync(0);
    return {
      session,
      profile: http.expectOne('/Account/User'),
      permissions: http.expectOne('/Account/Permissions'),
    };
  }

  it('publishes the viewer only after both uncached reads match the same verified sign-in', async () => {
    const grants = TestBed.inject(PermissionsService);
    expect(auth.authenticationState()).toEqual({ status: 'checking' });
    expect(auth.isAuthenticated()).toBeUndefined();
    const { session, profile, permissions } = await probe();
    for (const { request } of [session, profile, permissions]) {
      expect(request.method).toBe('GET');
      expect(request.headers.get('Cache-Control')).toBe('no-store');
      expect(request.headers.get('ngsw-bypass')).toBe('true');
      expect(request.headers.get('X-RTM-Staff-Session')).toBe(request === session.request ? null : marker);
    }
    profile.flush(user);
    await vi.advanceTimersByTimeAsync(0);
    expect(auth.user()).toBeUndefined();
    expect(grants.permissions()).toBeUndefined();
    expect(auth.session.locked()).toBe(true);
    permissions.flush(['settings:view']);
    await vi.advanceTimersByTimeAsync(0);

    expect(auth.authenticationState()).toEqual({ status: 'authenticated' });
    expect(auth.isAuthenticated()).toBe(true);
    expect(auth.user()).toEqual(user);
    expect(grants.permissions()).toEqual(['settings:view']);
    expect(auth.session.locked()).toBe(false);
  });

  it('distinguishes anonymous access from a failed check without loading private data', async () => {
    http.expectOne('/Account/Session').flush(null, { status: 401, statusText: 'Unauthorized' });
    await vi.advanceTimersByTimeAsync(0);

    expect(auth.authenticationState()).toEqual({ status: 'unauthenticated' });
    expect(auth.isAuthenticated()).toBe(false);
    expect(auth.user()).toBeNull();
    expect(auth.session.phase()).toBe('anonymous');
  });

  it('recovers from a failed startup probe with an explicit retry', async () => {
    http.expectOne('/Account/Session').flush(null, { status: 503, statusText: 'Unavailable' });
    await vi.advanceTimersByTimeAsync(0);
    expect(auth.authenticationState()).toEqual({ status: 'error' });
    expect(auth.isAuthenticated()).toBeUndefined();
    expect(auth.user()).toBeUndefined();

    auth.retryAuthenticationCheck();
    expect(auth.authenticationState()).toEqual({ status: 'checking' });
    const { profile, permissions } = await probe();
    profile.flush(user);
    permissions.flush([]);
    await vi.advanceTimersByTimeAsync(0);
    expect(auth.isAuthenticated()).toBe(true);
    expect(auth.user()).toEqual(user);
  });

  it('keeps already returned grants private when the profile cannot be verified', async () => {
    const grants = TestBed.inject(PermissionsService);
    const { profile, permissions } = await probe();
    permissions.flush(['superadmin']);
    await vi.advanceTimersByTimeAsync(0);
    expect(grants.hasPermission('settings:edit')).toBe(false);
    profile.flush(null, { status: 503, statusText: 'Unavailable' });
    await vi.advanceTimersByTimeAsync(0);

    expect(auth.authenticationState()).toEqual({ status: 'error' });
    expect(auth.isAuthenticated()).toBeUndefined();
    expect(auth.session.viewer()).toBeNull();
    expect(auth.session.locked()).toBe(true);
    expect(grants.hasPermission('settings:edit')).toBe(false);
  });

  it.each([
    { profile: { ...user, sub: '' }, grants: ['superadmin'] },
    { profile: { ...user, sub: 12 }, grants: ['superadmin'] },
    { profile: user, grants: ['superadmin', null] },
    { profile: user, grants: 'superadmin' },
  ])('fails closed on a malformed account snapshot %#', async (payload) => {
    const { profile, permissions } = await probe();
    profile.flush(payload.profile);
    if (!permissions.cancelled) permissions.flush(payload.grants);
    await vi.advanceTimersByTimeAsync(0);
    expect(auth.authenticationState()).toEqual({ status: 'error' });
    expect(auth.session.locked()).toBe(true);
    expect(auth.session.viewer()).toBeNull();
  });
});
