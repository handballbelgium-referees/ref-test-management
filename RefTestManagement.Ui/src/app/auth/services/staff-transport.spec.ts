import { HttpHeaders, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ApolloClient, ApolloLink, InMemoryCache } from '@apollo/client';
import { parse } from 'graphql';
import { Subject, switchMap } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { StaffSession } from './staff-session';
import { staffStreamLink, resumeStaffStreams, clearStaffCache, staffDispatchLink, StaffRequestInterrupted, staffSessionLink } from './staff-transport';

const marker = 'A'.repeat(64);
const header = 'X-RTM-Staff-Session';
const detail = 'query GetRefTestById($id: ID!) { refTest(id: $id) { id } }';
const change = 'mutation UpdateRefTestDetails { updateRefTestDetails { refTest { id } } }';

describe('Staff transport', () => {
  let http: HttpTestingController;
  let session: StaffSession;
  let cache: InMemoryCache;
  let client: ApolloClient;
  let sent: { headers?: HttpHeaders; replies: Subject<ApolloLink.Result> }[];

  function configure(...intermediate: ApolloLink[]) {
    const transport = new ApolloLink(operation => {
      const replies = new Subject<ApolloLink.Result>();
      const headers = operation.getContext()['headers'];
      sent.push({ headers: headers instanceof HttpHeaders ? headers : undefined, replies });
      return replies;
    });
    const link = ApolloLink.from([
      resumeStaffStreams(session),
      staffSessionLink(session, cache),
      ...intermediate,
      staffDispatchLink(session),
      transport,
    ]);
    client = new ApolloClient({ cache, link, queryDeduplication: false });
  }

  function start(document: string, context = {}) {
    const observer = { next: vi.fn(), error: vi.fn(), complete: vi.fn() };
    const subscription = ApolloLink.execute(
      client.link, { query: parse(document), context }, { client },
    ).subscribe(observer);
    return { ...observer, subscription };
  }

  async function verify() {
    http.expectOne('/Account/Session').flush({ version: 1, marker });
    http.expectOne('/Account/User').flush({ sub: 'a', name: 'A', email: null, picture: null });
    http.expectOne('/Account/Permissions').flush(['settings:view']);
    await vi.advanceTimersByTimeAsync(0);
  }

  beforeEach(async () => {
    vi.useFakeTimers();
    vi.stubGlobal('BroadcastChannel', undefined);
    vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible');
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    session = TestBed.inject(StaffSession);
    cache = new InMemoryCache();
    sent = [];
    await verify();
  });

  afterEach(() => {
    client.stop();
    http.verify();
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it.each([
    'query GetPrivacyNotice { __typename }',
    'mutation SaveRefTestProgress { __typename }',
    'subscription RefTestSessionLock { __typename }',
  ])('does not bind or disconnect public operations during retirement — %s', document => {
    configure();
    const observer = start(document);
    session.refused({ status: 409 });
    expect(sent).toHaveLength(1);
    expect(sent[0].headers?.has(header)).not.toBe(true);
    sent[0].replies.next({ data: { __typename: 'Result' } });
    sent[0].replies.complete();
    expect(observer.next).toHaveBeenCalledOnce();
    expect(observer.complete).toHaveBeenCalledOnce();
    expect(observer.error).not.toHaveBeenCalled();
  });

  it.each(['UnknownOperation', 'SendReport'])('rejects unclassified or wrong-case %s', name => {
    configure();
    const observer = start('mutation ' + name + ' { __typename }');
    expect(sent).toHaveLength(0);
    expect(observer.error).toHaveBeenCalledWith(expect.any(StaffRequestInterrupted));
  });

  it.each(['sendReport', 'CreateRefTests', 'PreviewApplicationSettings', 'PreviewMailboxReview', 'ApplyMailboxReview'])(
    'checks %s afresh and sends it once with the verified header', async name => {
      configure();
      const observer = start('mutation ' + name + ' { __typename }');
      expect(sent).toHaveLength(0);
      await verify();
      expect(sent).toHaveLength(1);
      expect(sent[0].headers?.get(header)).toBe(marker);
      sent[0].replies.next({ data: { __typename: 'Mutation' } });
      sent[0].replies.complete();
      expect(observer.next).toHaveBeenCalledOnce();
      expect(observer.complete).toHaveBeenCalledOnce();
      expect(observer.error).not.toHaveBeenCalled();
    },
  );

  it('does not dispatch when another account has replaced the owner during preflight', async () => {
    configure();
    const observer = start(change);
    http.expectOne('/Account/Session').flush({ version: 1, marker: 'B'.repeat(64) });
    await vi.advanceTimersByTimeAsync(0);
    expect(session.phase()).toBe('retired');
    expect(sent).toHaveLength(0);
    expect(observer.subscription.closed).toBe(true);
    expect(observer.next).not.toHaveBeenCalled();
  });

  it('does not send an abandoned write after its preflight resolves', async () => {
    configure();
    const observer = start(change);
    observer.subscription.unsubscribe();
    await verify();
    expect(sent).toHaveLength(0);
    expect(observer.next).not.toHaveBeenCalled();
    expect(observer.error).not.toHaveBeenCalled();
    expect(observer.complete).not.toHaveBeenCalled();
  });

  it('cancels a delayed dispatch if the verified owner is lost after preflight', async () => {
    const gate = new Subject<void>();
    configure(new ApolloLink((operation, forward) => gate.pipe(switchMap(() => forward(operation)))));
    const observer = start(change);
    await verify();
    expect(gate.observed).toBe(true);
    session.refused({ status: 401 });
    expect(gate.observed).toBe(false);
    gate.next();
    expect(sent).toHaveLength(0);
    expect(observer.subscription.closed).toBe(true);
    expect(observer.next).not.toHaveBeenCalled();
  });

  it.each(['privateSignal', 'templateSignal'])(
    'checks a cancelled %s again at physical dispatch', async key => {
      const gate = new Subject<void>();
      configure(new ApolloLink((operation, forward) => gate.pipe(switchMap(() => forward(operation)))));
      const request = new AbortController();
      const observer = start(change, { [key]: request.signal });
      await verify();
      request.abort();
      gate.next();
      expect(sent).toHaveLength(0);
      expect(observer.error).toHaveBeenCalledWith(expect.any(StaffRequestInterrupted));
      expect(observer.next).not.toHaveBeenCalled();
    },
  );

  it('distinguishes a blocked preflight from an interrupted transmission', async () => {
    configure();
    const observer = start(change);
    http.expectOne('/Account/Session').flush(null, { status: 503, statusText: 'Unavailable' });
    await vi.advanceTimersByTimeAsync(0);
    expect(sent).toHaveLength(0);
    expect(observer.next).not.toHaveBeenCalled();
    expect(observer.subscription.closed).toBe(true);
    expect(session.notice()).toBe('notSent');
  });

  it('flags an interrupted transmission, discards late success and never replays on return', async () => {
    configure();
    const observer = start(change);
    await verify();
    expect(sent).toHaveLength(1);
    window.dispatchEvent(new Event('offline'));
    expect(session.notice()).toBe('uncertain');
    expect(sent[0].replies.observed).toBe(false);
    expect(observer.subscription.closed).toBe(true);
    const calls = [observer.error.mock.calls.length, observer.complete.mock.calls.length];
    window.dispatchEvent(new Event('online'));
    await verify();
    sent[0].replies.next({ data: { updateRefTestDetails: null } });
    sent[0].replies.complete();
    expect(observer.next).not.toHaveBeenCalled();
    expect([observer.error.mock.calls.length, observer.complete.mock.calls.length]).toEqual(calls);
    expect(sent).toHaveLength(1);
  });

  it('drops a delayed refusal from an old query while accepting a new identical query', async () => {
    configure();
    const query = parse(detail);
    const variables = { id: 'same' };
    const read = () => client.query({ query, variables, fetchPolicy: 'network-only' });
    const first = read().then(() => true, () => false);
    await vi.advanceTimersByTimeAsync(0);
    expect(sent).toHaveLength(1);
    expect(sent[0].headers?.get(header)).toBe(marker);
    window.dispatchEvent(new Event('pagehide'));
    expect(sent[0].replies.observed).toBe(false);
    window.dispatchEvent(new Event('pageshow'));
    await verify();
    const next = read();
    await vi.advanceTimersByTimeAsync(0);
    expect(sent).toHaveLength(2);
    sent[0].replies.error({ statusCode: 409 });
    expect(session.phase()).toBe('ready');
    const data = { refTest: { __typename: 'RefTest', id: 'same' } };
    sent[1].replies.next({ data });
    sent[1].replies.complete();
    await vi.advanceTimersByTimeAsync(0);
    expect(await first).toBe(false);
    expect((await next).data).toEqual(data);
  });

  it('prevents a synchronous cache hit for an identical staff query after retirement', async () => {
    configure();
    const query = parse(detail);
    const variables = { id: 'one' };
    const data = { refTest: { __typename: 'RefTest', id: 'one' } };
    cache.writeQuery({ query, variables, data });
    const read = () => client.query({ query, variables, fetchPolicy: 'cache-first' });
    expect((await read()).data).toEqual(data);
    session.refused({ status: 409 });
    expect(cache.readQuery({ query, variables })).toBeNull();
    await expect(read()).rejects.toBeInstanceOf(StaffRequestInterrupted);
    expect(sent).toHaveLength(0);
  });

  it('restarts the staff stream only after verification and never for a retired account', async () => {
    configure();
    const observer = start('subscription RefTestsUpdated { refTestsUpdated { __typename } }');
    expect(sent[0].headers?.get(header)).toBe(marker);
    window.dispatchEvent(new Event('pagehide'));
    expect(sent[0].replies.observed).toBe(false);
    window.dispatchEvent(new Event('pageshow'));
    expect(sent).toHaveLength(1);
    await verify();
    expect(sent).toHaveLength(2);
    expect(sent[1].headers?.get(header)).toBe(marker);
    sent[0].replies.next({ data: {} });
    expect(observer.next).not.toHaveBeenCalled();
    session.refused({ status: 409 });
    expect(sent[1].replies.observed).toBe(false);
    expect(observer.complete).toHaveBeenCalledOnce();
    window.dispatchEvent(new Event('focus'));
    expect(sent).toHaveLength(2);
  });

  it.each([true, false])('holds a reply until the pending check confirms ownership (%s)', async same => {
    configure();
    const observer = start(detail);
    const check = session.verify();
    sent[0].replies.next({ data: { refTest: { id: 'temporary' } } });
    sent[0].replies.complete();
    expect(observer.next).not.toHaveBeenCalled();
    expect(observer.complete).not.toHaveBeenCalled();
    if (same) await verify();
    else http.expectOne('/Account/Session').flush({ version: 1, marker: 'B'.repeat(64) });
    expect(await check).toBe(same);
    expect(observer.next).toHaveBeenCalledTimes(same ? 1 : 0);
    expect(observer.complete).toHaveBeenCalledTimes(same ? 1 : 0);
    expect(observer.subscription.closed).toBe(true);
  });

  it('sends one bound staff SSE handshake and retires on a refused connection', async () => {
    const fetch = vi.fn(async (_url: string, _init: RequestInit) =>
      new Response(null, { status: 409 }));
    vi.stubGlobal('fetch', fetch);
    const link = ApolloLink.from([resumeStaffStreams(session), staffSessionLink(session, cache),
      staffDispatchLink(session), staffStreamLink(session)]);
    client = new ApolloClient({ link, cache });
    const observer = start('subscription RefTestsUpdated { refTestsUpdated { __typename } }');
    await vi.advanceTimersByTimeAsync(1_000);
    expect(fetch).toHaveBeenCalledOnce();
    expect(new Headers(fetch.mock.calls[0][1].headers).get(header)).toBe(marker);
    expect(session.phase()).toBe('retired');
    expect(observer.next).not.toHaveBeenCalled();
    expect(observer.subscription.closed).toBe(true);
    await vi.advanceTimersByTimeAsync(30_000);
    expect(fetch).toHaveBeenCalledOnce();
  });

  it('honors an authoritative refusal even while a routine check is pending', async () => {
    configure();
    const observer = start(detail);
    const check = session.verify();
    const pending = http.expectOne('/Account/Session');
    sent[0].replies.error({ status: 409 });
    expect(session.phase()).toBe('retired');
    expect(pending.cancelled).toBe(true);
    expect(await check).toBe(false);
    expect(observer.next).not.toHaveBeenCalled();
    expect(observer.subscription.closed).toBe(true);
  });

  it('handles a current session refusal before any retry or private callback', () => {
    configure();
    const observer = start(detail);
    sent[0].replies.error({ status: 409 });
    expect(session.phase()).toBe('retired');
    expect(observer.error).toHaveBeenCalledWith(expect.any(StaffRequestInterrupted));
    expect(observer.subscription.closed).toBe(true);
    expect(observer.next).not.toHaveBeenCalled();
    expect(sent).toHaveLength(1);
  });

  it('removes optimistic staff records and cannot recreate them with a delayed mutation reply', async () => {
    configure();
    const optimisticResponse = {
      updateRefTestDetails: {
        __typename: 'UpdateRefTestDetailsPayload', refTest: { __typename: 'RefTest', id: 'old' },
      },
    };
    const update = vi.fn();
    const result = client.mutate({
      mutation: parse(change), optimisticResponse, update,
    }).then(() => true, () => false);
    await vi.advanceTimersByTimeAsync(0);
    await verify();
    expect(cache.extract(true)['RefTest:old']).toBeDefined();
    expect(update).toHaveBeenCalledOnce();
    session.refused({ status: 401 });
    expect(cache.extract(true)['RefTest:old']).toBeUndefined();
    sent[0].replies.next({ data: optimisticResponse });
    sent[0].replies.complete();
    await vi.advanceTimersByTimeAsync(0);
    expect(await result).toBe(false);
    expect(cache.extract()['RefTest:old']).toBeUndefined();
    expect(update).toHaveBeenCalledOnce();
  });

  it('evicts all staff argument variants, mutation data and unreachable entities but keeps public roots', () => {
    configure();
    const query = parse(`query Mixed {
      enabledLanguages
      privacyNotice { id }
      refTestByToken { id }
      first: refTests(after: "a") { id }
      second: refTests(after: "b") { id }
      auditLogs { id }
      refTestTitles
    }`);
    cache.writeQuery({ query, data: {
      enabledLanguages: ['en'],
      privacyNotice: { __typename: 'PrivacyNotice', id: 'public' },
      refTestByToken: { __typename: 'ParticipantRefTest', id: 'one' },
      first: [{ __typename: 'RefTest', id: 'one' }],
      second: [{ __typename: 'RefTest', id: 'two' }],
      auditLogs: [{ __typename: 'AuditLog', id: 'log' }],
      refTestTitles: ['staff'],
    } });
    cache.writeQuery({
      id: 'ROOT_MUTATION',
      query: parse('query Write { sendReport { id } }'),
      data: { sendReport: { __typename: 'Report', id: 'pending' } },
    });
    expect(cache.extract()['RefTest:two']).toBeDefined();
    session.refused({ statusCode: 401 });
    const cleared = cache.extract(true);
    expect(cleared['ROOT_QUERY']).toEqual({
      __typename: 'Query',
      enabledLanguages: ['en'],
      privacyNotice: { __ref: 'PrivacyNotice:public' },
      refTestByToken: { __ref: 'ParticipantRefTest:one' },
    });
    expect(cleared['PrivacyNotice:public']).toBeDefined();
    expect(cleared['ParticipantRefTest:one']).toBeDefined();
    expect(cleared['ROOT_MUTATION']?.['sendReport']).toBeUndefined();
    for (const id of ['RefTest:one', 'RefTest:two', 'AuditLog:log', 'Report:pending']) {
      expect(cleared[id]).toBeUndefined();
    }
    clearStaffCache(cache);
    expect(cache.extract(true)).toEqual(cleared);
  });
});
