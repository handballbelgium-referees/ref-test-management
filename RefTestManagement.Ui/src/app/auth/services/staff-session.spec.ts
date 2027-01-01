import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { StaffSession } from './staff-session';

class TestChannel {
  readonly postMessage = vi.fn();
  readonly close = vi.fn();
  onmessage: ((event: MessageEvent) => void) | null = null;

  receive(data: unknown) {
    this.onmessage?.(new MessageEvent('message', { data }));
  }
}

describe('StaffSession', () => {
  const probe = '/Account/Session';
  const proof = { version: 1, marker: 'A'.repeat(64) };
  const user = { sub: 'a', name: 'A', email: null, picture: null };
  let http: HttpTestingController;
  let channel: TestChannel;
  let visibility: DocumentVisibilityState;

  beforeEach(() => {
    vi.useFakeTimers();
    visibility = 'visible';
    vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility);
    vi.stubGlobal('BroadcastChannel', class extends TestChannel {
      constructor() {
        super();
        channel = this;
      }
    });
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    http.verify();
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  function respond(grants = ['settings:view']) {
    http.expectOne(probe).flush(proof);
    http.expectOne('/Account/User').flush(user);
    http.expectOne('/Account/Permissions').flush(grants);
  }

  async function ready() {
    const session = TestBed.inject(StaffSession);
    respond();
    await vi.advanceTimersByTimeAsync(0);
    expect(session.phase()).toBe('ready');
    return session;
  }

  it('consumes the neutral landing without interrupting sibling work', async () => {
    window.history.replaceState(null, '', '/?staff-return');
    const session = await ready();
    expect(window.location.search).toBe('');
    expect(channel.postMessage).not.toHaveBeenCalled();
    session.refused({ status: 409 });
    expect(channel.postMessage).toHaveBeenCalledWith('recheck');
  });

  it('uses one foreground timer and preserves the same viewer and work on renewal', async () => {
    const store = vi.spyOn(Storage.prototype, 'setItem');
    const session = await ready();
    const first = session.viewer();
    const lifetime = session.lifetime;
    await vi.advanceTimersByTimeAsync(59_000);
    http.expectNone(probe);
    expect(session.fresh()).toBe(true);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(session.locked()).toBe(true);
    expect(await session.beforeWrite()).toBe(false);
    respond();
    await vi.advanceTimersByTimeAsync(0);
    expect(session.locked()).toBe(false);
    expect(session.viewer()).toBe(first);
    expect(lifetime.aborted).toBe(false);
    expect(channel.postMessage.mock.calls).toEqual([['recheck']]);
    expect(store).not.toHaveBeenCalled();
  });

  it('blocks overdue interactions even before a delayed timer can run', async () => {
    const session = await ready();
    vi.setSystemTime(Date.now() + 60_001);
    expect(session.fresh()).toBe(false);
    expect(session.locked()).toBe(true);
    respond();
    await vi.advanceTimersByTimeAsync(0);
    expect(session.fresh()).toBe(true);
  });

  it('requires a separate check for each write and rejects changed grants before dispatch', async () => {
    const session = await ready();
    const allowed = session.beforeWrite();
    respond();
    expect(await allowed).toBe(true);
    const denied = session.beforeWrite();
    respond([]);
    expect(await denied).toBe(false);
    expect(session.viewer()?.grants).toEqual([]);
  });

  it('treats a forged hint as a demand to verify, never as proof or a reason to echo', async () => {
    const session = await ready();
    const first = session.viewer();
    channel.receive({ type: 'recheck', signedOut: true });
    http.expectNone(probe);
    channel.receive('recheck');
    expect(session.locked()).toBe(true);
    expect(session.viewer()).toBe(first);
    const outdated = http.expectOne(probe);
    channel.receive('recheck');
    expect(outdated.cancelled).toBe(true);
    respond();
    await vi.advanceTimersByTimeAsync(0);
    expect(session.viewer()).toBe(first);
    expect(session.locked()).toBe(false);
    expect(channel.postMessage.mock.calls).toEqual([['recheck']]);
  });

  it('cannot accept a completed write check when a new hint arrived before publication', async () => {
    const session = await ready();
    const pending = session.beforeWrite();
    respond();
    channel.receive('recheck');
    expect(await pending).toBe(false);
    expect(session.locked()).toBe(true);
    respond();
    await vi.advanceTimersByTimeAsync(0);
    expect(session.phase()).toBe('ready');
  });

  it('supersedes a pending return after a visible window loses focus without a channel', async () => {
    vi.stubGlobal('BroadcastChannel', undefined);
    const session = await ready();
    window.dispatchEvent(new Event('focus'));
    http.expectOne(probe).flush(proof);
    const user = http.expectOne('/Account/User');
    const permissions = http.expectOne('/Account/Permissions');
    window.dispatchEvent(new Event('blur'));
    window.dispatchEvent(new Event('focus'));
    expect(user.cancelled && permissions.cancelled).toBe(true);
    expect(session.locked()).toBe(true);
    http.expectOne(probe).flush({ ...proof, marker: 'B'.repeat(64) });
    await vi.advanceTimersByTimeAsync(0);
    expect(session.phase()).toBe('retired');
  });

  it('cancels private work synchronously while hidden and coalesces equivalent return events', async () => {
    const session = await ready();
    const lifetime = session.lifetime;
    const suspended = vi.fn(() => expect(session.locked()).toBe(true));
    session.onSuspend(suspended);
    const pending = session.verify();
    http.expectOne(probe).flush(proof);
    const profile = http.expectOne('/Account/User');
    const permissions = http.expectOne('/Account/Permissions');
    visibility = 'hidden';
    document.dispatchEvent(new Event('visibilitychange'));
    expect(suspended).toHaveBeenCalled();
    expect(lifetime.aborted).toBe(true);
    expect(profile.cancelled && permissions.cancelled).toBe(true);
    expect(await pending).toBe(false);
    channel.receive('recheck');
    await vi.advanceTimersByTimeAsync(120_000);
    http.expectNone(probe);

    visibility = 'visible';
    document.dispatchEvent(new Event('visibilitychange'));
    window.dispatchEvent(new Event('focus'));
    window.dispatchEvent(new Event('focus'));
    expect(session.locked()).toBe(true);
    respond();
    await vi.advanceTimersByTimeAsync(0);
    expect(session.phase()).toBe('ready');
    expect(session.lifetime.aborted).toBe(false);
  });

  it.each([
    { leave: 'pagehide', enter: 'pageshow' },
    { leave: 'offline', enter: 'online' },
  ])('remains closed after $leave until a new check on $enter succeeds', async ({ leave, enter }) => {
    const session = await ready();
    const first = session.viewer();
    window.dispatchEvent(new Event(leave));
    expect(session.locked()).toBe(true);
    expect(await session.verify()).toBe(false);
    expect(await session.beforeWrite()).toBe(false);
    await vi.advanceTimersByTimeAsync(60_000);
    http.expectNone(probe);
    window.dispatchEvent(new Event(enter));
    window.dispatchEvent(new Event(enter));
    expect(session.locked()).toBe(true);
    respond();
    await vi.advanceTimersByTimeAsync(0);
    expect(session.viewer()).toBe(first);
    expect(session.phase()).toBe('ready');
  });

  it('bounds the entire account check and can recover a locked draft after timeout', async () => {
    const session = await ready();
    const first = session.viewer();
    const pending = session.verify();
    await vi.advanceTimersByTimeAsync(9_000);
    http.expectOne(probe).flush(proof);
    http.expectOne('/Account/User').flush(user);
    const grants = http.expectOne('/Account/Permissions');
    await vi.advanceTimersByTimeAsync(1_000);
    expect(await pending).toBe(false);
    expect(grants.cancelled).toBe(true);
    expect(session.phase()).toBe('unavailable');
    expect(session.locked()).toBe(true);
    expect(session.viewer()).toBe(first);
    const retry = session.verify();
    respond();
    expect(await retry).toBe(true);
  });

  it.each([
    '<html></html>',
    { version: 2, marker: proof.marker },
    { version: 1, marker: 'invalid' },
    { ...proof, extra: true },
  ])('does not request private data after an invalid session response %#', async (payload) => {
    const session = TestBed.inject(StaffSession);
    http.expectOne(probe).flush(payload);
    await vi.advanceTimersByTimeAsync(0);
    expect(session.phase()).toBe('unavailable');
    expect(session.locked()).toBe(true);
    expect(session.viewer()).toBeNull();
  });

  it.each(['missing', 'blocked'])('retains poll and write protection with a %s channel', async mode => {
    vi.stubGlobal('BroadcastChannel', mode === 'missing' ? undefined : class {
      constructor() { throw new Error('Unavailable'); }
    });
    const session = await ready();
    const write = session.beforeWrite();
    respond();
    expect(await write).toBe(true);
    await vi.advanceTimersByTimeAsync(60_000);
    http.expectOne(probe).flush(null, { status: 401, statusText: 'Unauthorized' });
    await vi.advanceTimersByTimeAsync(0);
    expect(session.phase()).toBe('retired');
    expect(session.viewer()).toBeNull();
  });

  it('retires before fetching even the same subject again after a fresh sign-in', async () => {
    const session = await ready();
    const lifetime = session.lifetime;
    const dispose = vi.fn(() => {
      expect(session.phase()).toBe('retired');
      expect(session.viewer()).toBeNull();
      expect(lifetime.aborted).toBe(true);
    });
    session.onRetire(dispose);
    channel.receive('recheck');
    http.expectOne(probe).flush({ version: 1, marker: 'B'.repeat(64) });
    await vi.advanceTimersByTimeAsync(0);
    expect(dispose).toHaveBeenCalledTimes(1);
    expect(channel.postMessage.mock.calls).toEqual([['recheck'], ['recheck']]);
    window.dispatchEvent(new Event('pageshow'));
    channel.receive('recheck');
    expect(await session.verify()).toBe(false);
    expect(await session.beforeWrite()).toBe(false);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(session.phase()).toBe('retired');
    expect(dispose).toHaveBeenCalledTimes(1);
  });

  it('clears private work before bound logout and sends only fixed start and completion hints', async () => {
    const session = await ready();
    channel.postMessage.mockClear();
    const logout = session.logout();
    expect(session.phase()).toBe('retired');
    expect(session.viewer()).toBeNull();
    expect(channel.postMessage.mock.calls).toEqual([['recheck']]);
    const request = http.expectOne({ method: 'POST', url: '/Account/Logout' });
    expect(request.request.headers.get('X-RTM-Staff-Session')).toBe(proof.marker);
    request.flush({ destination: 'https://issuer.invalid/logout' });
    expect(await logout).toBe('https://issuer.invalid/logout');
    expect(channel.postMessage.mock.calls).toEqual([['recheck'], ['recheck']]);
  });

  it('closes the channel, aborts active checks and detaches listeners on disposal', async () => {
    const session = await ready();
    const lifetime = session.lifetime;
    const pending = session.verify();
    const request = http.expectOne(probe);
    TestBed.resetTestingModule();
    expect(channel.close).toHaveBeenCalledOnce();
    expect(request.cancelled).toBe(true);
    expect(lifetime.aborted).toBe(true);
    expect(await pending).toBe(false);
    window.dispatchEvent(new Event('focus'));
    window.dispatchEvent(new Event('pageshow'));
    await vi.advanceTimersByTimeAsync(120_000);
    http.expectNone(probe);
  });
});
