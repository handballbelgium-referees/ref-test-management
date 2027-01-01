import { HttpHeaders, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { createEnvironmentInjector, DOCUMENT, EnvironmentInjector } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ApolloClient, ApolloLink, InMemoryCache } from '@apollo/client';
import { parse } from 'graphql';
import { Subject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { StaffSession } from './staff-session';
import { staffDispatchLink, StaffRequestInterrupted, staffSessionLink } from './staff-transport';

// The only cross-document state is the synthetic browser sign-in and this message bus.
// Deliver hints explicitly so a test can drop or delay them independently of HTTP.
const ports = new Set<TestChannel>();
const posted: unknown[] = [];
class TestChannel {
  private readonly inbox: unknown[] = [];
  onmessage?: (event: MessageEvent) => void;

  constructor(readonly name: string) { ports.add(this); }
  close() { ports.delete(this); }
  postMessage(message: unknown) {
    posted.push(message);
    for (const other of ports) {
      if (other !== this && other.name === this.name) other.inbox.push(message);
    }
  }
  deliver() {
    expect(this.inbox.length).toBeGreaterThan(0);
    this.onmessage?.(new MessageEvent('message', { data: this.inbox.shift() }));
  }
}

const header = 'X-RTM-Staff-Session';
const settle = () => vi.advanceTimersByTimeAsync(0);
const credentials = (subject: 'A' | 'B', generation: number) => ({
  subject, proof: { version: 1, marker: String(generation).padStart(64, '0') },
});
let cookie: ReturnType<typeof credentials> | null;
const tabs: ReturnType<typeof openTab>[] = [];

function openTab() {
  const initial = cookie;
  const win = Object.assign(new EventTarget(), {
    navigator: { onLine: true }, location: new URL('https://example.invalid/settings'),
  });
  const doc = Object.assign(new EventTarget(), { defaultView: win, visibilityState: 'visible', cookie: '' });
  const injector = createEnvironmentInjector([
    provideHttpClient(), provideHttpClientTesting(), { provide: DOCUMENT, useValue: doc }, StaffSession,
  ], TestBed.inject(EnvironmentInjector));
  const http = injector.get(HttpTestingController);
  const session = injector.get(StaffSession);
  const channel = [...ports].at(-1);
  const cache = new InMemoryCache();
  const dispatched: { name: string; bound: boolean; reply: Subject<ApolloLink.Result> }[] = [];
  const terminal = new ApolloLink(operation => {
    const headers = operation.getContext()['headers'];
    const bound = headers instanceof HttpHeaders && headers.has(header);
    if (bound) expect(headers.get(header) === cookie?.proof.marker).toBe(true);
    const reply = new Subject<ApolloLink.Result>();
    dispatched.push({ name: operation.operationName ?? '', bound, reply });
    return reply;
  });
  const link = ApolloLink.from([staffSessionLink(session, cache), staffDispatchLink(session), terminal]);
  const client = new ApolloClient({ link, cache });
  return {
    session, http, win, doc, client, cache, dispatched,
    deliver: () => channel!.deliver(),
    run(operation: string) {
      const observer = { next: vi.fn(), error: vi.fn(), complete: vi.fn() };
      const subscription = ApolloLink.execute(link, {
        query: parse(operation + ' { __typename }'),
      }, { client }).subscribe(observer);
      return { ...observer, subscription };
    },
    async answer() {
      const probe = http.expectOne('/Account/Session');
      if (!cookie) probe.flush(null, { status: 401, statusText: 'Unauthorized' });
      else {
        probe.flush(cookie.proof);
        if (initial === cookie) {
          const user = http.expectOne('/Account/User');
          const grants = http.expectOne('/Account/Permissions');
          for (const read of [user, grants]) {
            expect(read.request.headers.get(header) === cookie.proof.marker).toBe(true);
          }
          user.flush({ sub: cookie.subject, name: cookie.subject, email: null, picture: null });
          grants.flush(['settings:*', 'ref-tests:*']);
        } else {
          http.expectNone('/Account/User');
          http.expectNone('/Account/Permissions');
        }
      }
      await settle();
    },
    close() {
      client.stop();
      injector.destroy();
      http.verify();
    },
  };
}

async function start() {
  const tab = openTab();
  tabs.push(tab);
  await tab.answer();
  expect(tab.session.phase()).toBe('ready');
  return tab;
}

describe('Independent staff documents sharing one browser sign-in', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.stubGlobal('BroadcastChannel', TestChannel);
    TestBed.configureTestingModule({});
    cookie = credentials('A', 1);
  });

  afterEach(() => {
    for (const tab of tabs.splice(0)) tab.close();
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
    vi.useRealTimers();
    expect(ports.size).toBe(0);
    expect(posted.splice(0).every(message => message === 'recheck')).toBe(true);
  });

  it.each(['A', 'B'] as const)('rejects a pending write check after a fresh sign-in as %s with identical grants', async next => {
    const first = await start();
    const onRetire = vi.fn();
    first.session.onRetire(onRetire);
    const pending = first.session.beforeWrite();
    first.http.expectOne('/Account/Session').flush(cookie!.proof);
    const profile = first.http.expectOne('/Account/User');
    const grants = first.http.expectOne('/Account/Permissions');

    cookie = credentials(next, 2);
    const second = await start();
    const verified = second.session.viewer();
    expect(first.session).not.toBe(second.session);
    first.deliver();
    expect(first.session.locked()).toBe(true);
    expect(profile.cancelled && grants.cancelled).toBe(true);
    expect(await pending).toBe(false);
    await first.answer();
    expect(first.session.viewer()).toBeNull();
    expect(onRetire).toHaveBeenCalledOnce();
    second.deliver();
    await second.answer();
    expect(second.session.viewer()).toBe(verified);
    expect(posted).toHaveLength(3);
    first.win.dispatchEvent(new Event('pageshow'));
    expect(await first.session.beforeWrite()).toBe(false);
    first.http.expectNone('/Account/Session');
  });

  it('keeps outage recovery local and checks both logout hints without an echo loop', async () => {
    const first = await start();
    const owner = first.session.viewer();
    const second = await start();
    first.deliver();
    first.http.expectOne('/Account/Session').flush(null, { status: 503, statusText: 'Offline' });
    await settle();
    expect(first.session.phase()).toBe('unavailable');
    expect(first.session.viewer()).toBe(owner);
    expect(second.session.locked()).toBe(false);
    const recovery = first.session.verify();
    await first.answer();
    expect(await recovery).toBe(true);
    expect(first.session.viewer()).toBe(owner);
    expect(posted).toHaveLength(2);

    const logout = second.session.logout();
    first.deliver();
    expect(first.session.locked()).toBe(true);
    const old = first.http.expectOne('/Account/Session');
    const request = second.http.expectOne({ method: 'POST', url: '/Account/Logout' });
    expect(request.request.headers.get(header) === cookie!.proof.marker).toBe(true);
    cookie = null;
    request.flush({ destination: 'https://example.invalid/' });
    await logout;
    first.deliver();
    expect(old.cancelled).toBe(true);
    await first.answer();
    second.deliver();
    expect(posted).toHaveLength(5);
    expect(first.session.phase()).toBe('retired');
    expect(second.session.phase()).toBe('retired');
  });

  it.each(['missing', 'dropped'])('detects an account switch within the visible polling interval with %s hints', async mode => {
    if (mode === 'missing') vi.stubGlobal('BroadcastChannel', undefined);
    const first = await start();
    cookie = credentials('B', 2);
    const second = await start();
    await vi.advanceTimersByTimeAsync(59_000);
    first.http.expectNone('/Account/Session');
    await vi.advanceTimersByTimeAsync(1_000);
    expect(first.session.locked()).toBe(true);
    await first.answer();
    await second.answer();
    expect(first.session.phase()).toBe('retired');
    expect(second.session.phase()).toBe('ready');
  });

  it('does not dispatch a report on a missed account change, even immediately after polling', async () => {
    const first = await start();
    cookie = credentials('B', 2);
    const second = await start();
    const write = first.run('mutation sendReport');
    await first.answer();
    expect(write.error).toHaveBeenCalledWith(expect.any(StaffRequestInterrupted));
    expect(first.dispatched).toHaveLength(0);
    expect(second.dispatched).toHaveLength(0);
    expect(first.session.phase()).toBe('retired');
  });

  it('evicts the old detail and rejects its delayed response when both tabs request the same ID', async () => {
    const query = parse('query GetRefTestById { refTest(id: "fixture") { id version } }');
    const data = (version: number) => ({ refTest: { __typename: 'RefTest', id: 'fixture', version } });
    const first = await start();
    first.cache.writeQuery({ query, data: data(1) });
    const pending = first.client.query({ query, fetchPolicy: 'network-only' }).then(() => true, () => false);
    await settle();
    expect(first.dispatched).toHaveLength(1);
    cookie = credentials('B', 2);
    const second = await start();
    expect(second.cache.readQuery({ query })).toBeNull();
    const current = second.client.query({ query, fetchPolicy: 'network-only' });
    await settle();
    second.dispatched[0].reply.next({ data: data(2) });
    second.dispatched[0].reply.complete();
    await current;
    first.deliver();
    await first.answer();
    first.dispatched[0].reply.next({ data: data(1) });
    first.dispatched[0].reply.complete();
    expect(await pending).toBe(false);
    expect(first.cache.readQuery({ query })).toBeNull();
    expect(second.cache.readQuery({ query })).toEqual(data(2));
  });

  it.each([
    'UpdateRefTestDetails', 'ApplyApplicationSettings', 'sendReport',
    'PreviewMailboxReview', 'ApplyMailboxReview',
  ])(
    'isolates a late %s receipt without stopping participant work in the old tab', async operation => {
      const first = await start();
      const lock = first.run('subscription RefTestSessionLock');
      const extension = first.run('subscription RefTestTimeExtended');
      const write = first.run('mutation ' + operation);
      await first.answer();
      const [lockRequest, timeRequest, sent] = first.dispatched;
      expect(sent.name).toBe(operation);
      expect(sent.bound).toBe(true);
      first.doc.visibilityState = 'hidden';
      first.doc.dispatchEvent(new Event('visibilitychange'));
      expect(sent.reply.observed).toBe(false);
      expect(first.session.notice()).toBe('uncertain');
      cookie = credentials('B', 2);
      const second = await start();
      first.deliver();
      first.http.expectNone('/Account/Session');
      first.doc.visibilityState = 'visible';
      first.doc.dispatchEvent(new Event('visibilitychange'));
      first.win.dispatchEvent(new Event('focus'));
      await first.answer();
      expect(first.session.phase()).toBe('retired');
      sent.reply.next({ data: { __typename: 'Synthetic' } });
      sent.reply.complete();
      expect(write.next).not.toHaveBeenCalled();
      expect(write.error).toHaveBeenCalledOnce();
      expect(first.session.notice()).toBeNull();
      expect(second.session.notice()).toBeNull();
      expect(second.dispatched).toHaveLength(0);

      const progress = first.run('mutation SaveRefTestProgress');
      const privacy = first.run('mutation RequestPersonalDataExport');
      const requests = [lockRequest, timeRequest, ...first.dispatched.slice(3)];
      expect(requests).toHaveLength(4);
      for (const request of requests) {
        expect(request.bound).toBe(false);
        request.reply.next({ data: { __typename: 'Synthetic' } });
        request.reply.complete();
      }
      for (const result of [lock, extension, progress, privacy]) {
        expect(result.next).toHaveBeenCalledOnce();
        expect(result.error).not.toHaveBeenCalled();
        expect(result.subscription.closed).toBe(true);
      }
    },
  );
});
