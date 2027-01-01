import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { computed, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { NavigationStart, provideRouter, Router } from '@angular/router';
import { Subject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Auth } from '../auth/services/auth';
import { FeatureCapabilities } from './feature-capabilities';

describe('FeatureCapabilities', () => {
  const url = '/Account/Capabilities?version=4';
  const previousUrl = '/Account/Capabilities?version=3';
  const allowed = {
    version: 2,
    actions: ['CreateStandalone', 'StaffLiveUpdates', 'RequestReports'],
    reportFormats: ['PDF', 'XLSX'],
  };
  const denied = { version: 2, actions: [], reportFormats: [] };
  const user = signal<{ sub: string; name?: string } | null | undefined>(undefined);
  const phase = signal('checking');
  const permissions = signal<string[] | undefined>(undefined);
  const marker = 'A'.repeat(64);
  const refused = vi.fn();
  const removeVerified = vi.fn();
  const removeSuspend = vi.fn();
  let verified: () => Promise<void>;
  let suspend: () => void;
  let http: HttpTestingController;
  let service: FeatureCapabilities;
  let navigation: Subject<NavigationStart>;
  let visibility: DocumentVisibilityState;

  beforeEach(() => {
    vi.useFakeTimers();
    visibility = 'visible';
    vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility);
    user.set({ sub: 'staff-1' });
    phase.set('ready');
    permissions.set(['ref-tests:*']);
    vi.clearAllMocks();
    const snapshot = computed(() => {
      const current = user();
      const grants = permissions();
      return current && grants ? { user: current, grants } : null;
    });
    const session = {
      phase,
      viewer: computed(() => ['anonymous', 'retired'].includes(phase()) ? null : snapshot()),
      headers: () => ({
        'X-RTM-Staff-Session': marker, 'Cache-Control': 'no-store', 'ngsw-bypass': 'true',
      }),
      refused,
      onVerified: (callback: () => Promise<void>) => {
        verified = callback;
        return removeVerified;
      },
      onSuspend: (callback: () => void) => {
        suspend = callback;
        return removeSuspend;
      },
    };
    navigation = new Subject<NavigationStart>();
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: Auth, useValue: { session } },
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
    expect(request.request.headers.getAll('X-RTM-Staff-Session')?.length).toBe(1);
    expect(request.request.headers.get('X-RTM-Staff-Session') === marker).toBe(true);
    expect(request.request.headers.get('Cache-Control')).toBe('no-store');
    expect(request.request.headers.get('ngsw-bypass')).toBe('true');
    request.flush(allowed);
    await first;
    expect(service.status()).toBe('ready');
    expect(service.has('CreateStandalone')).toBe(true);
    expect(service.has('CreateSessions')).toBe(false);
    expect(service.has('Templates')).toBe(false);
    expect(service.has('ManageParticipantGroups')).toBe(false);
    expect(service.has('ImportParticipantGroups')).toBe(false);
    expect(service.reportFormats()).toEqual(['PDF', 'XLSX']);
  });

  it.each([
    { actions: [], manage: false, use: false },
    { actions: ['ManageParticipantGroups'], manage: true, use: false },
    { actions: ['CreateSessions', 'ImportParticipantGroups'], manage: false, use: true },
    { actions: ['CreateStandalone', 'ManageParticipantGroups', 'ImportParticipantGroups'], manage: true, use: true },
  ])('keeps the v4 group actions independent for $actions', async ({ actions, manage, use }) => {
    permissions.set(['participant-groups:*', 'ref-tests:*']);
    const pending = service.refresh();
    http.expectOne(url).flush({ version: 4, actions, reportFormats: [] });
    await pending;
    expect(service.status()).toBe('ready');
    expect(service.has('ManageParticipantGroups')).toBe(manage);
    expect(service.has('ImportParticipantGroups')).toBe(use);
    permissions.set(['ref-tests:*']);
    expect(service.has('ManageParticipantGroups')).toBe(false);
    expect(service.has('ImportParticipantGroups')).toBe(false);
  });

  it('retries the empty unsupported-version response once and keeps only v3 capabilities', async () => {
    permissions.set(['ref-tests:create', 'templates:view', 'participant-groups:*']);
    const pending = service.refresh();
    http.expectOne(url).flush(null, { status: 400, statusText: 'Bad Request' });
    const fallback = http.expectOne(previousUrl);
    expect(fallback.request.headers.get('X-RTM-Staff-Session') === marker).toBe(true);
    expect(fallback.request.headers.get('Cache-Control')).toBe('no-store');
    expect(fallback.request.headers.get('ngsw-bypass')).toBe('true');
    fallback.flush({ version: 3, actions: ['CreateSessions', 'Templates'], reportFormats: [] });
    await pending;
    expect(service.status()).toBe('ready');
    expect(service.has('CreateSessions')).toBe(true);
    expect(service.has('Templates')).toBe(true);
    expect(service.has('ManageParticipantGroups')).toBe(false);
    expect(service.has('ImportParticipantGroups')).toBe(false);
  });

  it.each([400, 401, 403, 409, 503, 0])('does not negotiate on an unrelated failure (%s)', async status => {
    const pending = service.refresh();
    const request = http.expectOne(url);
    if (status === 0) request.error(new ProgressEvent('error'));
    else request.flush(status === 400 ? { error: 'invalid' } : null, { status, statusText: 'Rejected' });
    http.expectNone(previousUrl);
    await pending;
    if (status === 401 || status === 409) expect(refused).toHaveBeenCalledWith(expect.objectContaining({ status }));
    expect(service.status()).toBe('unavailable');
  });

  it('rejects a second 400 and a v4 action returned to the v3 fallback', async () => {
    for (const fail of [true, false]) {
      const pending = service.refresh();
      http.expectOne(url).flush(null, { status: 400, statusText: 'Bad Request' });
      const fallback = http.expectOne(previousUrl);
      if (fail) fallback.flush(null, { status: 400, statusText: 'Bad Request' });
      else fallback.flush({ version: 4, actions: ['ManageParticipantGroups'], reportFormats: [] });
      await pending;
      expect(service.status()).toBe('unavailable');
      expect(service.has('ManageParticipantGroups')).toBe(false);
    }
  });

  it('aborts the older-host retry when the staff session ends', async () => {
    const pending = service.refresh();
    http.expectOne(url).flush(null, { status: 400, statusText: 'Bad Request' });
    const fallback = http.expectOne(previousUrl);
    phase.set('anonymous');
    TestBed.tick();
    expect(fallback.cancelled).toBe(true);
    await pending;
    expect(service.status()).toBe('anonymous');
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
    phase.set('anonymous');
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
    { ...allowed, version: 5 },
    { ...denied, version: 2, actions: ['ManageParticipantGroups'] },
    { ...denied, version: 3, actions: ['ManageParticipantGroups'] },
    { ...denied, version: 3, actions: ['CreateSessions', 'ImportParticipantGroups'] },
    { ...denied, version: 4, actions: ['ImportParticipantGroups'] },
    { ...denied, version: 4, actions: ['ManageParticipantGroups', 'ManageParticipantGroups'] },
    { ...denied, version: 4, actions: ['CreateSessions', 'UnknownAction'] },
    { ...denied, version: 4, unexpected: true },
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
    http.expectNone(previousUrl);
    await pending;
    expect(service.status()).toBe('unavailable');
    expect(service.has('CreateStandalone')).toBe(false);
    expect(service.reportFormats()).toEqual([]);
  });

  it('polls only when ready and visible and lets the session verify returns before refreshing', async () => {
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
    phase.set('checking');
    document.dispatchEvent(new Event('visibilitychange'));
    window.dispatchEvent(new Event('focus'));
    http.expectNone(url);
    const resumed = verified();
    await complete();
    await resumed;
    window.dispatchEvent(new Event('offline'));
    phase.set('unavailable');
    suspend();
    await vi.advanceTimersByTimeAsync(30_000);
    http.expectNone(url);
    window.dispatchEvent(new Event('online'));
    http.expectNone(url);
    phase.set('checking');
    const online = verified();
    await complete();
    await online;
    phase.set('ready');
    TestBed.tick();
    navigation.next(new NavigationStart(1, '/ref-tests'));
    await complete();
    navigation.next(new NavigationStart(2, '/ref-test/take'));
    expect(service.status()).toBe('anonymous');
    TestBed.tick();
    await vi.advanceTimersByTimeAsync(30_000);
    http.expectNone(url);
  });

  it('supersedes a poll while retaining the mounted draft projection on a profile-only refresh', async () => {
    const first = service.refresh();
    http.expectOne(url).flush(allowed);
    await first;
    const poll = service.refresh();
    const outdated = http.expectOne(url);
    phase.set('checking');
    user.set({ sub: 'staff-1', name: 'Updated' });
    const current = verified();
    expect(outdated.cancelled).toBe(true);
    await poll;
    TestBed.tick();
    expect(service.has('CreateStandalone')).toBe(true);
    expect(service.reportFormats()).toEqual(allowed.reportFormats);
    const request = http.expectOne(url);
    await service.refresh(true);
    http.expectNone(url);
    request.flush(denied);
    await current;
    expect(service.has('CreateStandalone')).toBe(false);
    expect(service.has('StaffLiveUpdates')).toBe(false);
  });

  it('drops a response suspended before publication and requires a new bound decision on return', async () => {
    const first = service.refresh();
    http.expectOne(url).flush(allowed);
    await first;
    const stale = service.refresh();
    http.expectOne(url).flush(denied);
    phase.set('unavailable');
    suspend();
    await stale;
    expect(service.has('CreateStandalone')).toBe(true);
    await service.refresh();
    http.expectNone(url);
    phase.set('checking');
    const current = verified();
    http.expectOne(url).flush(null, { status: 503, statusText: 'Unavailable' });
    await current;
    expect(service.status()).toBe('unavailable');
    expect(service.has('CreateStandalone')).toBe(false);
    expect(service.has('StaffLiveUpdates')).toBe(false);
    http.expectNone(previousUrl);
  });

  it('passes a fallback identity refusal to the session and unregisters both hooks on disposal', async () => {
    const pending = service.refresh();
    http.expectOne(url).flush(null, { status: 400, statusText: 'Bad Request' });
    http.expectOne(previousUrl).flush(null, { status: 409, statusText: 'Conflict' });
    await pending;
    expect(refused).toHaveBeenCalledWith(expect.objectContaining({ status: 409 }));
    http.expectNone(url);
    TestBed.resetTestingModule();
    expect(removeVerified).toHaveBeenCalledOnce();
    expect(removeSuspend).toHaveBeenCalledOnce();
  });

  it('never sends a request without an identity and a current grant snapshot', async () => {
    user.set(undefined);
    phase.set('checking');
    TestBed.tick();
    expect(service.status()).toBe('loading');
    user.set(null);
    phase.set('unavailable');
    TestBed.tick();
    expect(service.status()).toBe('unavailable');
    user.set({ sub: 'staff-1' });
    phase.set('ready');
    permissions.set([]);
    TestBed.tick();
    await service.refresh();
    expect(service.has('CreateStandalone')).toBe(false);
    http.expectNone(url);
  });
});
