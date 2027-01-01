import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { NavigationStart, provideRouter, Router } from '@angular/router';
import { Subject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from './feature-capabilities';

describe('FeatureCapabilities', () => {
  const url = '/Account/Capabilities?version=3';
  const allowed = {
    version: 2,
    actions: ['CreateStandalone', 'StaffLiveUpdates', 'RequestReports'],
    reportFormats: ['PDF', 'XLSX'],
  };
  const denied = { version: 2, actions: [], reportFormats: [] };
  const user = signal<{ sub: string } | null | undefined>(undefined);
  const state = signal({ status: 'checking' });
  const permissions = signal<string[] | undefined>(undefined);
  let http: HttpTestingController;
  let service: FeatureCapabilities;
  let navigation: Subject<NavigationStart>;
  let visibility: DocumentVisibilityState;

  beforeEach(() => {
    vi.useFakeTimers();
    visibility = 'visible';
    vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility);
    user.set({ sub: 'staff-1' });
    state.set({ status: 'authenticated' });
    permissions.set(['ref-tests:*']);
    navigation = new Subject<NavigationStart>();
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: Auth, useValue: { authenticationState: state, user } },
        { provide: PermissionsService, useValue: { permissions } },
      ],
    });
    vi.spyOn(TestBed.inject(Router), 'events', 'get').mockReturnValue(navigation);
    http = TestBed.inject(HttpTestingController);
    service = TestBed.inject(FeatureCapabilities);
  });

  afterEach(() => {
    http.verify({ ignoreCancelled: true });
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  it('shares an uncached request and keeps original actions on a v2 server without templates', async () => {
    TestBed.tick();
    expect(service.status()).toBe('loading');
    expect(service.has('CreateStandalone')).toBe(false);
    const first = service.refresh();
    expect(service.refresh()).toBe(first);
    const request = http.expectOne(url);
    expect(request.request.method).toBe('GET');
    expect(request.request.headers.get('Cache-Control')).toBe('no-store');
    expect(request.request.headers.get('ngsw-bypass')).toBe('true');
    request.flush(allowed);
    await first;
    expect(service.status()).toBe('ready');
    expect(service.has('CreateStandalone')).toBe(true);
    expect(service.has('CreateSessions')).toBe(false);
    expect(service.has('Templates')).toBe(false);
    expect(service.reportFormats()).toEqual(['PDF', 'XLSX']);
  });

  it('drops the v3 template action immediately when grants change and ignores the stale refresh', async () => {
    permissions.set(['ref-tests:create', 'templates:view']);
    const available = { ...denied, version: 3, actions: ['CreateStandalone', 'Templates'] };
    const first = service.refresh();
    http.expectOne(url).flush(available);
    await first;
    expect(service.has('Templates')).toBe(true);
    const stale = service.refresh();
    http.expectOne(url).flush(available);
    permissions.set(['ref-tests:create']);
    expect(service.has('Templates')).toBe(false);
    await stale;
    TestBed.tick();
    const current = service.refresh();
    http.expectOne(url).flush({ ...denied, version: 3, actions: ['CreateStandalone'] });
    await current;
    expect(service.has('CreateStandalone')).toBe(true);
    expect(service.has('Templates')).toBe(false);
  });

  it('rejects a completed response that races an identity or grant change and clears on logout', async () => {
    const obsolete = service.refresh();
    http.expectOne(url).flush(allowed);
    user.set({ sub: 'staff-2' });
    await obsolete;
    TestBed.tick();
    expect(service.has('CreateStandalone')).toBe(false);
    const pending = http.expectOne(url);
    permissions.set(['audit-logs:view']);
    TestBed.tick();
    expect(pending.cancelled).toBe(true);
    const next = service.refresh();
    http.expectOne(url).flush({ ...denied, actions: ['AuditBrowser'] });
    await next;
    expect(service.has('AuditBrowser')).toBe(true);
    expect(service.reportFormats()).toEqual([]);
    state.set({ status: 'unauthenticated' });
    expect(service.status()).toBe('anonymous');
    expect(service.has('AuditBrowser')).toBe(false);
    TestBed.tick();
    await service.refresh();
    http.expectNone(url);
  });

  it('cancels a pre-change request and stops staff events on a failed refresh', async () => {
    TestBed.tick();
    const pending = http.expectOne(url);
    const fresh = service.refresh(true);
    expect(pending.cancelled).toBe(true);
    http.expectOne(url).flush(allowed);
    await fresh;
    TestBed.tick();
    const stopped = vi.fn();
    const subscription = service.staffUpdatesStopped$.subscribe(stopped);
    expect(stopped).not.toHaveBeenCalled();
    const failed = service.refresh();
    http.expectOne(url).flush(null, { status: 503, statusText: 'Unavailable' });
    await failed;
    TestBed.tick();
    expect(service.status()).toBe('unavailable');
    expect(service.has('StaffLiveUpdates')).toBe(false);
    expect(service.reportFormats()).toEqual([]);
    expect(stopped).toHaveBeenCalledTimes(1);
    subscription.unsubscribe();
  });

  it.each([
    { ...allowed, version: 1 },
    { ...allowed, version: 4 },
    { ...allowed, actions: [...allowed.actions, 'Templates'] },
    { ...allowed, actions: [...allowed.actions, 'CreateStandalone'] },
    { ...denied, version: 3, actions: ['Templates'] },
    { ...denied, version: 3, actions: ['CreateSessions', 'Templates', 'Templates'] },
    { ...denied, version: 3, actions: ['CreateSessions', 'DispatchReports'] },
    { ...denied, version: 3, actions: ['UnknownAction'] },
    { ...allowed, actions: ['UnknownAction'] },
    { ...allowed, reportFormats: ['EXCEL'] },
    { ...allowed, reportFormats: [] },
    { ...denied, reportFormats: ['PDF'] },
  ])('fails closed for an incompatible contract %#', async (value) => {
    const pending = service.refresh();
    http.expectOne(url).flush(value);
    await pending;
    expect(service.status()).toBe('unavailable');
    expect(service.has('CreateStandalone')).toBe(false);
    expect(service.reportFormats()).toEqual([]);
  });

  it('refreshes on visible ticks, focus, online and navigation but skips hidden and participant work', async () => {
    const complete = async () => {
      http.expectOne(url).flush(allowed);
      await Promise.resolve();
    };
    TestBed.tick();
    await complete();
    await vi.advanceTimersByTimeAsync(30_000);
    await complete();
    visibility = 'hidden';
    await vi.advanceTimersByTimeAsync(30_000);
    http.expectNone(url);
    visibility = 'visible';
    document.dispatchEvent(new Event('visibilitychange'));
    window.dispatchEvent(new Event('focus'));
    await complete();
    window.dispatchEvent(new Event('offline'));
    expect(service.status()).toBe('unavailable');
    window.dispatchEvent(new Event('online'));
    await complete();
    navigation.next(new NavigationStart(1, '/ref-tests'));
    await complete();
    navigation.next(new NavigationStart(2, '/ref-test/take'));
    expect(service.status()).toBe('anonymous');
    TestBed.tick();
    await vi.advanceTimersByTimeAsync(30_000);
    http.expectNone(url);
  });

  it('never sends a request without an identity and a current grant snapshot', async () => {
    user.set(undefined);
    TestBed.tick();
    expect(service.status()).toBe('loading');
    user.set(null);
    TestBed.tick();
    expect(service.status()).toBe('unavailable');
    user.set({ sub: 'staff-1' });
    permissions.set([]);
    TestBed.tick();
    await service.refresh();
    expect(service.has('CreateStandalone')).toBe(false);
    http.expectNone(url);
  });
});
