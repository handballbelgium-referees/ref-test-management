import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { FactoryProvider, LOCALE_ID, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ApolloClient, ApolloLink, InMemoryCache, ServerError } from '@apollo/client';
import { Apollo } from 'apollo-angular';
import { parse } from 'graphql';
import { createClient } from 'graphql-sse';
import { firstValueFrom, of } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { appConfig, createSseLink, lazySseLink } from './app.config';
import { StaffSession } from './auth/services/staff-session';
import { staffOperations, StaffRequestInterrupted } from './auth/services/staff-transport';
import { MailboxReviewData } from './mailbox-review/mailbox-review-data';
import { ErrorReporter } from './services/error-reporter';
import { FeatureCapabilities } from './services/feature-capabilities';
import { LanguageConfig } from './services/language-config';
import {
  AcceptPrivacyNoticeGQL, GetParticipantGroupMembersGQL, GetPrivacyNoticeGQL, GetRefTestByTokenDocument,
  GetRefTestTemplatesGQL, RetireRefTestTemplateGQL, StartRefTestDocument, UpdateRefTestDetailsGQL,
} from '../../graphql/generated';

const subscriptionOperations = [
  {
    name: 'RefTestTimeExtended',
    field: 'refTestTimeExtended',
    document:
      'subscription RefTestTimeExtended($token: String!) { refTestTimeExtended(token: $token) { id } }',
    variables: { token: 'participant-token' },
  },
  {
    name: 'RefTestUpdated',
    field: 'refTestUpdated',
    document: 'subscription RefTestUpdated($id: ID!) { refTestUpdated(id: $id) { __typename } }',
    variables: { id: 'ref-test-id' },
  },
  {
    name: 'RefTestsUpdated',
    field: 'refTestsUpdated',
    document: 'subscription RefTestsUpdated { refTestsUpdated { __typename } }',
    variables: {},
  },
  {
    name: 'RefTestSessionLock',
    field: 'refTestSessionLock',
    document:
      'subscription RefTestSessionLock($token: String!, $sessionId: String!) { refTestSessionLock(token: $token, sessionId: $sessionId) { status } }',
    variables: { token: 'test-token', sessionId: 'test-session' },
  },
] as const;

interface TestSseConnection {
  readonly signal?: AbortSignal;
  send(result: unknown): void;
  complete(): void;
  close(): void;
}

class TestSseTransport {
  readonly connections: TestSseConnection[] = [];
  private _activeConnections = 0;

  get activeConnections(): number {
    return this._activeConnections;
  }

  readonly fetch: typeof fetch = async (_input, init) => {
    let controller!: ReadableStreamDefaultController<Uint8Array>;
    let isOpen = true;
    const body = new ReadableStream<Uint8Array>({
      start: (streamController) => {
        controller = streamController;
      },
    });
    this._activeConnections++;

    const finish = (close: boolean) => {
      if (!isOpen) return;
      isOpen = false;
      this._activeConnections--;
      if (close) controller.close();
      else controller.error(new Error('Connection aborted'));
    };
    const sendEvent = (event: string, data?: unknown) => {
      const encodedData = data === undefined ? '' : `data: ${JSON.stringify(data)}\n`;
      controller.enqueue(new TextEncoder().encode(`event: ${event}\n${encodedData}\n`));
    };
    const connection: TestSseConnection = {
      signal: init?.signal ?? undefined,
      send: (result) => {
        if (isOpen) sendEvent('next', result);
      },
      complete: () => {
        if (isOpen) sendEvent('complete');
      },
      close: () => finish(true),
    };
    this.connections.push(connection);

    if (init?.signal?.aborted) finish(false);
    else init?.signal?.addEventListener('abort', () => finish(false), { once: true });

    return { ok: true, status: 200, statusText: 'OK', body } as Response;
  };
}

class TestVisibilityDocument extends EventTarget {
  visibilityState: DocumentVisibilityState = 'hidden';

  show(): void {
    this.visibilityState = 'visible';
    this.dispatchEvent(new Event('visibilitychange'));
  }
}

function createTestClient(transport: TestSseTransport) {
  return createClient({
    url: '/graphql',
    fetchFn: transport.fetch,
    retryAttempts: Infinity,
    retry: async () => {},
  });
}

function executeSubscription(
  link: ApolloLink,
  client: ApolloClient,
  document: string,
  variables: Record<string, string>,
) {
  return ApolloLink.execute(
    link,
    { query: parse(document), variables },
    { client },
  );
}

describe('app locale configuration', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('derives LOCALE_ID from the resolved language', () => {
    const localeIdProvider = appConfig.providers?.find(
      (provider): provider is FactoryProvider =>
        typeof provider === 'object' &&
        provider !== null &&
        'provide' in provider &&
        provider.provide === LOCALE_ID,
    );

    if (!localeIdProvider) {
      throw new Error('LOCALE_ID provider is not configured.');
    }

    TestBed.configureTestingModule({
      providers: [
        localeIdProvider,
        { provide: LanguageConfig, useValue: { initialLanguage: 'fr' } },
      ],
    });

    expect(TestBed.inject(LOCALE_ID)).toBe('fr-BE');
  });
});

describe('private GraphQL transport', () => {
  afterEach(() => TestBed.resetTestingModule());

  function expectOnlySignal(calls: unknown[][], code: 'CLIENT_OPERATION' | 'CLIENT_STREAM') {
    // Keep unexpected arguments out of the assertion output as well.
    expect(calls.length).toBe(1);
    expect(calls[0].length).toBe(1);
    expect(calls[0][0] === code).toBe(true);
  }

  function privateTransport() {
    const report = vi.fn();
    const refresh = vi.fn().mockResolvedValue(undefined);
    const lifetime = new AbortController();
    const phase = signal('ready');
    const beforeWrite = vi.fn<() => Promise<boolean>>().mockResolvedValue(true);
    const session = {
      viewer: signal({ user: { sub: 'staff' }, grants: ['ref-tests:*'] }),
      fresh: () => phase() === 'ready',
      phase,
      lifetime: lifetime.signal,
      headers: () => ({
        'X-RTM-Staff-Session': 'A'.repeat(64), 'Cache-Control': 'no-store', 'ngsw-bypass': 'true',
      }),
      beforeWrite,
      onRetire: () => () => {},
      onSuspend: () => () => {},
      onVerified: () => () => {},
      onReady: () => () => {},
      refused: vi.fn(),
      notice: signal<string | null>(null),
    };
    TestBed.configureTestingModule({
      providers: [
        ...appConfig.providers,
        provideHttpClientTesting(),
        MailboxReviewData,
        { provide: StaffSession, useValue: session },
        { provide: FeatureCapabilities, useValue: { refresh } },
        { provide: ErrorReporter, useValue: { report } },
        {
          provide: LanguageConfig,
          useValue: {
            initialLanguage: 'en',
            getAvailableLanguages: () => of([]),
            initializeLanguages: () => of('en'),
          },
        },
      ],
    });
    const http = TestBed.inject(HttpTestingController);
    return { http, report, refresh, session, lifetime };
  }

  async function startOperation(document: string) {
    const { http, report, refresh, session } = privateTransport();
    const client = TestBed.inject(Apollo).client;
    const error = vi.fn();
    ApolloLink.execute(client.link, { query: parse(document) }, { client }).subscribe({ error });
    const request = await vi.waitFor(() => http.expectOne('/graphql'), { interval: 1 });
    expect(session.beforeWrite).toHaveBeenCalledTimes(document.startsWith('mutation ') ? 1 : 0);
    const expectedHeaders = request.request.body.operationName === 'GetEnabledLanguages' ? 0 : 1;
    expect(request.request.headers.getAll('X-RTM-Staff-Session')?.length ?? 0).toBe(expectedHeaders);
    return { http, request, report, error, refresh, session };
  }

  it('requires a separate successful preflight before dispatching any staff mutation', async () => {
    const { http, session, report } = privateTransport();
    const client = TestBed.inject(Apollo).client;
    session.beforeWrite.mockResolvedValue(false);
    for (const name of staffOperations['mutation']) {
      const request = ApolloLink.execute(client.link, {
        query: parse('mutation ' + name + ' { __typename }'),
      }, { client });
      await expect(firstValueFrom(request), name).rejects.toBeInstanceOf(StaffRequestInterrupted);
      http.expectNone('/graphql');
    }
    expect(session.beforeWrite).toHaveBeenCalledTimes(36);
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it.each([false, true])('settles private Apollo writes cancelled after dispatch (%s)', async sent => {
    const { http, session, report } = privateTransport();
    const client = TestBed.inject(Apollo).client;
    const controller = new AbortController();
    if (!sent) session.beforeWrite.mockReturnValue(new Promise<boolean>(() => {}));
    const result = client.mutate({
      mutation: parse('mutation UpdateRefTestDetails { updateRefTestDetails { id } }'),
      context: { privateSignal: controller.signal },
      optimisticResponse: { updateRefTestDetails: { __typename: 'RefTest', id: 'temporary' } },
    }).then(() => 'saved', () => 'interrupted');
    await vi.waitFor(() => expect(session.beforeWrite).toHaveBeenCalledOnce());
    const request = sent ? http.expectOne('/graphql') : undefined;
    controller.abort();
    expect(await result).toBe('interrupted');
    if (request) expect(request.cancelled).toBe(true);
    expect(session.notice()).toBe(sent ? 'uncertain' : 'notSent');
    expect(client.cache.extract(true)).not.toHaveProperty('RefTest:temporary');
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it.each(['denied', 'retired'])('does not send an edit if its fresh session check is %s', async decision => {
    const { http, report, session, lifetime } = privateTransport();
    const client = TestBed.inject(Apollo).client;
    let resolve!: (approved: boolean) => void;
    session.beforeWrite.mockReturnValueOnce(new Promise<boolean>(done => { resolve = done; }));
    const next = vi.fn();
    const request = ApolloLink.execute(client.link, {
      query: parse('mutation UpdateRefTestDetails { __typename }'),
    }, { client }).subscribe({ next, error: () => undefined });
    await vi.waitFor(() => expect(session.beforeWrite).toHaveBeenCalledOnce());
    http.expectNone('/graphql');
    if (decision === 'retired') {
      session.phase.set('retired');
      lifetime.abort();
    }
    resolve(decision === 'retired');
    await vi.waitFor(() => expect(request.closed).toBe(true));
    http.expectNone('/graphql');
    expect(session.notice()).toBe(decision === 'retired' ? null : 'notSent');
    expect(next).not.toHaveBeenCalled();
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it.each([
    'query GetEnabledLanguages', 'query GetPrivacyNotice', 'query GetRefTestByToken',
    'mutation AcceptPrivacyNotice', 'mutation CreateRefTestSession', 'mutation StartRefTest',
    'mutation ConfirmPrivacyWithdrawal',
  ])(
    'keeps %s independent of a retired staff session', async operation => {
      const { http, session, lifetime } = privateTransport();
      session.phase.set('retired');
      lifetime.abort();
      const client = TestBed.inject(Apollo).client;
      const next = vi.fn();
      const subscription = ApolloLink.execute(client.link, {
        query: parse(`${operation} { __typename }`),
      }, { client }).subscribe({ next });
      const request = http.expectOne('/graphql');
      expect(request.request.headers.has('X-RTM-Staff-Session')).toBe(false);
      expect(session.beforeWrite).not.toHaveBeenCalled();
      request.flush({ data: { __typename: 'SyntheticResult' } });
      await vi.waitFor(() => expect(subscription.closed).toBe(true));
      expect(next).toHaveBeenCalledOnce();
      http.verify();
    },
  );

  it.each([
    'CreateRefTests', 'CreateRefTestsFromGroups', 'CreateExamSession', 'AddParticipantGroupMember', 'sendReport',
    'PreviewMailboxReview', 'ApplyMailboxReview',
  ])(
    'surfaces a dropped %s response once without replaying the submission', async name => {
      const { request, error, report, http, session } = await startOperation(`mutation ${name} { __typename }`);
      expect(request.request.headers.get('Cache-Control')).toBe('no-store');
      expect(request.request.headers.get('ngsw-bypass')).toBe('true');
      request.error(new ProgressEvent('error'));
      await vi.waitFor(() => expect(error).toHaveBeenCalledOnce());
      expect(session.notice()).toBe('uncertain');
      expect(report).not.toHaveBeenCalled();
      http.verify();
    },
  );

  it('preflights the private mailbox lookup and decision separately and never replays a lost decision', async () => {
    const { http, report, session, refresh } = privateTransport();
    const data = TestBed.inject(MailboxReviewData);
    const cache = TestBed.inject(Apollo).client.cache;
    const before = cache.extract();
    const email = 'synthetic@example.invalid';
    const request = async (name: string) => {
      const post = await vi.waitFor(() => http.expectOne({ method: 'POST', url: '/graphql' }));
      expect(post.request.body.operationName).toBe(name);
      expect(post.request.body.variables.input.email).toBe(email);
      expect(post.request.body.query).not.toContain(email);
      expect(post.request.headers.getAll('X-RTM-Staff-Session')).toHaveLength(1);
      expect(post.request.headers.get('Cache-Control')).toBe('no-store');
      expect(post.request.headers.get('ngsw-bypass')).toBe('true');
      expect(post.request.withCredentials).toBe(true);
      return post;
    };

    const preview = data.preview(email, 'RETAIN');
    const lookup = await request('PreviewMailboxReview');
    expect(session.beforeWrite).toHaveBeenCalledOnce();
    lookup.flush({ data: { previewMailboxReview: {
      availableActions: ['RETAIN'], raisedAtUtc: null, reviewDueAtUtc: null,
      interruption: null, receivedAtUtc: null, confirmation: 'opaque', errorCode: null,
    } } });
    expect((await preview).confirmation).toBe('opaque');
    expect(cache.extract()).toEqual(before);
    const decision = data.apply(email, 'RETAIN', 'opaque', true, false);
    const submission = await request('ApplyMailboxReview');
    expect(session.beforeWrite).toHaveBeenCalledTimes(2);
    submission.error(new ProgressEvent('error'));
    expect(await decision).toBe('UNKNOWN_OUTCOME');
    expect(cache.extract()).toEqual(before);
    expect(refresh).not.toHaveBeenCalled();
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it.each(['received', 'dropped'])('sends one private participant edit when the response is %s', async outcome => {
    const { http, report, session } = privateTransport();
    const cache = TestBed.inject(Apollo).client.cache;
    const before = cache.extract();
    const next = vi.fn();
    const error = vi.fn();
    const input = {
      id: 'target', firstName: 'Test', lastName: 'Fixture', email: 'corrected@example.invalid',
      expectedVersion: 7, confirmSameParticipant: true, resendInvitation: true,
    };
    const subscription = TestBed.inject(UpdateRefTestDetailsGQL).mutate({
      variables: { input }, fetchPolicy: 'no-cache', useMutationLoading: false,
    }).subscribe({ next, error });

    const request = await vi.waitFor(() => http.expectOne(req => req.method === 'POST' && req.url === '/graphql' &&
      req.body.operationName === 'UpdateRefTestDetails'));
    expect(session.beforeWrite).toHaveBeenCalledOnce();
    expect(request.request.headers.getAll('X-RTM-Staff-Session')?.length).toBe(1);
    expect(request.request.withCredentials).toBe(true);
    expect(request.request.headers.get('Cache-Control')).toBe('no-store');
    expect(request.request.headers.get('ngsw-bypass')).toBe('true');
    if (outcome === 'dropped') {
      request.error(new ProgressEvent('error'));
    } else {
      request.flush({ data: { updateRefTestDetails: {
        __typename: 'UpdateRefTestDetailsPayload', errors: null,
        refTest: { __typename: 'RefTest', id: input.id, recipientCorrectionOutcome: 'REQUESTED' },
      } } });
    }

    await vi.waitFor(() => expect(subscription.closed).toBe(true));
    expect(error).toHaveBeenCalledTimes(outcome === 'dropped' ? 1 : 0);
    expect(next).toHaveBeenCalledTimes(outcome === 'received' ? 1 : 0);
    expect(cache.extract()).toEqual(before);
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it.each(['received', 'dropped'])('submits one uncached notice choice when the response is %s', async outcome => {
    const { http, report, session } = privateTransport();
    const cache = TestBed.inject(Apollo).client.cache;
    const before = cache.extract();
    const next = vi.fn();
    const error = vi.fn();
    const input = {
      token: 'synthetic', noticeRevision: 'edition', noticeLanguage: 'fr', noticeVersion: 'v1',
      expectedAttemptId: 'attempt', noticeOfferRevision: '12',
    };
    const subscription = TestBed.inject(AcceptPrivacyNoticeGQL).mutate({
      variables: { input }, fetchPolicy: 'no-cache', useMutationLoading: false,
    }).subscribe({ next, error });

    const request = http.expectOne('/graphql');
    expect(request.request.body.operationName).toBe('AcceptPrivacyNotice');
    expect(request.request.body.variables.input).toEqual(input);
    expect(request.request.headers.has('X-RTM-Staff-Session')).toBe(false);
    expect(request.request.headers.get('Cache-Control')).toBe('no-store');
    expect(request.request.headers.get('ngsw-bypass')).toBe('true');
    expect(session.beforeWrite).not.toHaveBeenCalled();
    if (outcome === 'dropped') {
      request.error(new ProgressEvent('error'));
    } else {
      request.flush({ data: { acceptPrivacyNotice: {
        __typename: 'AcceptPrivacyNoticePayload', errors: null,
        participantRefTest: { __typename: 'ParticipantRefTest', id: 'attempt', noticeReceiptId: 'receipt-marker' },
      } } });
    }

    await vi.waitFor(() => expect(subscription.closed).toBe(true));
    expect(next).toHaveBeenCalledTimes(outcome === 'received' ? 1 : 0);
    expect(error).toHaveBeenCalledTimes(outcome === 'dropped' ? 1 : 0);
    expect(report).not.toHaveBeenCalled();
    expect(cache.extract()).toEqual(before);
    http.verify();
  });

  it('keeps offer reads independent and bypasses the service worker for both public requests', async () => {
    const { http, report, session } = privateTransport();
    const client = TestBed.inject(Apollo).client;
    const before = client.cache.extract();
    const notice = TestBed.inject(GetPrivacyNoticeGQL);
    const read = () => notice.fetch({
      variables: { language: 'nl' }, fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    }).subscribe();
    const first = read();
    const second = read();
    const attempt = ApolloLink.execute(client.link, {
      query: GetRefTestByTokenDocument, variables: { token: 'synthetic', includeNotice: true },
    }, { client }).subscribe();
    const requests = http.match('/graphql');
    expect(requests.map(r => r.request.body.operationName))
      .toEqual(['GetPrivacyNotice', 'GetPrivacyNotice', 'GetRefTestByToken']);
    for (const request of requests) {
      expect(request.request.headers.has('X-RTM-Staff-Session')).toBe(false);
      expect(request.request.headers.get('Cache-Control')).toBe('no-store');
      expect(request.request.headers.get('ngsw-bypass')).toBe('true');
    }
    requests[2].flush({ data: { refTestByToken: null } });
    requests[1].flush({ data: { privacyNotice: null } });
    requests[0].flush({ data: { privacyNotice: null } });
    await vi.waitFor(() => expect([first, second, attempt].every(s => s.closed)).toBe(true));
    expect(session.beforeWrite).not.toHaveBeenCalled();
    expect(report).not.toHaveBeenCalled();
    expect(client.cache.extract()).toEqual(before);
    http.verify();
  });

  it('retries Start with the same receipt and preserves the final failure if reporting throws', async () => {
    vi.useFakeTimers();
    try {
      const { http, report, session } = privateTransport();
      const client = TestBed.inject(Apollo).client;
      const error = vi.fn();
      const input = { token: 'synthetic', noticeReceiptId: 'receipt-marker' };
      report.mockImplementation(() => { throw new Error('Reporter unavailable'); });
      ApolloLink.execute(client.link, { query: StartRefTestDocument, variables: { input } }, { client })
        .subscribe({ error });
      for (let attempt = 0; attempt < 4; attempt++) {
        const request = http.expectOne('/graphql');
        expect(request.request.headers.has('X-RTM-Staff-Session')).toBe(false);
        expect(request.request.body.variables.input).toEqual(input);
        request.flush('receipt-marker', { status: 503, statusText: 'Unavailable' });
        await vi.advanceTimersByTimeAsync(5000);
        if (attempt < 3) expect(report).not.toHaveBeenCalled();
      }
      expect(session.beforeWrite).not.toHaveBeenCalled();
      expect(error).toHaveBeenCalledOnce();
      const failure: unknown = error.mock.calls[0][0];
      expect(ServerError.is(failure) && failure.statusCode === 503 && failure.bodyText === input.noticeReceiptId)
        .toBe(true);
      expectOnlySignal(report.mock.calls, 'CLIENT_OPERATION');
      http.verify();
    } finally {
      vi.useRealTimers();
    }
  });

  it.each([
    'query GetPrivacyNotice', 'mutation AcceptPrivacyNotice', 'mutation RequestPersonalDataExport',
    'mutation ConfirmPersonalDataExport', 'mutation RequestPrivacyWithdrawal',
    'mutation ConfirmPrivacyWithdrawal', 'mutation WithdrawConsent',
  ])('delivers %s errors privately without consulting the staff session', operation => {
    const { http, report, session } = privateTransport();
    const client = TestBed.inject(Apollo).client;
    const next = vi.fn();
    ApolloLink.execute(client.link, {
      query: parse(`${operation} { __typename }`),
    }, { client }).subscribe({ next });
    const request = http.expectOne('/graphql');
    expect(request.request.headers.has('X-RTM-Staff-Session')).toBe(false);
    const failure = { errors: [{ message: 'Synthetic rejection', extensions: { code: 'DENIED' } }] };
    request.flush(failure);
    expect(next).toHaveBeenCalledExactlyOnceWith(failure);
    expect(session.beforeWrite).not.toHaveBeenCalled();
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it.each([subscriptionOperations[0], subscriptionOperations[3]])(
    'keeps $name reconnects silent and reports only a fixed stream signal on GraphQL failure',
    async operation => {
      const { http, report, session } = privateTransport();
      const client = TestBed.inject(Apollo).client;
      const transport = new TestSseTransport();
      const next = vi.fn();
      const failure = { errors: [{
        message: 'Synthetic rejection', extensions: { code: 'DENIED', nested: operation.variables },
      }] };
      report.mockImplementation(() => { throw new Error('Reporter unavailable'); });
      vi.stubGlobal('fetch', transport.fetch);
      const subscription = executeSubscription(
        client.link, client, operation.document, operation.variables,
      ).subscribe({ next });
      try {
        await vi.waitFor(() => expect(transport.connections.length).toBe(1));
        transport.connections[0].close();
        await vi.waitFor(() => expect(transport.connections.length).toBe(2), { timeout: 3000 });
        expect(report).not.toHaveBeenCalled();
        transport.connections[1].send(failure);
        transport.connections[1].complete();
        await vi.waitFor(() => expect(subscription.closed).toBe(true));
        expect(next).toHaveBeenCalledExactlyOnceWith(failure);
        expectOnlySignal(report.mock.calls, 'CLIENT_STREAM');
        expect(session.beforeWrite).not.toHaveBeenCalled();
        http.verify();
      } finally {
        subscription.unsubscribe();
        vi.unstubAllGlobals();
      }
      expect(transport.activeConnections).toBe(0);
    },
  );

  it('keeps simultaneous private member reads independent, abortable and out of the cache', async () => {
    const { http, report } = privateTransport();
    const service = TestBed.inject(GetParticipantGroupMembersGQL);
    const read = (privateSignal: AbortSignal) => service.fetch({
      fetchPolicy: 'no-cache', errorPolicy: 'none', context: { queryDeduplication: false, privateSignal },
      variables: {
        purpose: 'SESSION', groupId: '00000000-0000-0000-0000-000000000001',
        expectedVersion: '1', offset: 0, limit: 20,
      },
    });
    const first = new AbortController();
    const abandoned = read(first.signal).subscribe({ error: () => undefined });
    const active = read(new AbortController().signal).subscribe();
    const requests = http.match('/graphql');
    expect(requests).toHaveLength(2);
    abandoned.unsubscribe();
    first.abort();
    await Promise.resolve();
    expect(requests[0].cancelled).toBe(true);
    expect(requests[1].cancelled).toBe(false);
    requests[1].flush({ data: { participantGroupMembers: { hasMore: false, items: [{
      __typename: 'ParticipantGroupMemberItem', id: 'opaque', version: '1',
      firstName: 'PrivateMarker', lastName: 'Fixture', email: 'test@example.invalid',
      confirmedAtUtc: '2027-01-01T00:00:00Z', expiresAtUtc: '2028-01-01T00:00:00Z',
    }] } } });
    await vi.waitFor(() => expect(active.closed).toBe(true));
    expect(JSON.stringify(TestBed.inject(Apollo).client.cache.extract())).not.toContain('PrivateMarker');
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it('invalidates access after an HTTP refusal without exposing a response or retrying', async () => {
    const { request, report, refresh, http } = await startOperation('query GetParticipantGroups { __typename }');
    request.flush('PrivateMarker', { status: 403, statusText: 'Forbidden' });
    await vi.waitFor(() => expect(refresh).toHaveBeenCalledWith(true));
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it('does not dispatch a scheduled read retry after suspension', async () => {
    vi.useFakeTimers();
    try {
      const { http, lifetime, report } = privateTransport();
      const client = TestBed.inject(Apollo).client;
      const error = vi.fn();
      ApolloLink.execute(client.link, { query: parse('query GetRefTests { __typename }') },
        { client }).subscribe({ error });
      http.expectOne('/graphql').error(new ProgressEvent('error'));
      lifetime.abort();
      await vi.advanceTimersByTimeAsync(15_000);
      expect(error).toHaveBeenCalledOnce();
      expect(report).not.toHaveBeenCalled();
      http.expectNone('/graphql');
      http.verify();
    } finally {
      vi.useRealTimers();
    }
  });

  it.each([401, 409])('stops a standard staff read on HTTP %s without retrying or reporting', async status => {
    const { request, error, report, http, session } = await startOperation('query GetRefTests { __typename }');
    request.flush(null, { status, statusText: 'Rejected' });
    await vi.waitFor(() => expect(error).toHaveBeenCalledOnce());
    expect(session.refused).toHaveBeenCalledOnce();
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it.each([false, true])('aborts the generated template request at the HTTP layer (write %s)', async writing => {
    const { http, report } = privateTransport();
    const controller = new AbortController();
    const context = { templateSignal: controller.signal, queryDeduplication: false };
    const subscription = writing
      ? TestBed.inject(RetireRefTestTemplateGQL).mutate({
        context, fetchPolicy: 'no-cache', variables: { input: {
          id: '00000000-0000-0000-0000-000000000001', inSession: false, expectedVersion: '1',
        } },
      }).subscribe({ error: () => undefined })
      : TestBed.inject(GetRefTestTemplatesGQL).fetch({
        context, fetchPolicy: 'no-cache', variables: { inSession: false, offset: 0, limit: 20 },
      }).subscribe({ error: () => undefined });
    const request = await vi.waitFor(() => http.expectOne('/graphql'));
    expect(request.cancelled).toBe(false);
    subscription.unsubscribe();
    controller.abort();
    await Promise.resolve();
    expect(request.cancelled).toBe(true);
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it.each([
    {
      document: 'mutation ApplyApplicationSettings { applyApplicationSettings { revision } }',
      response: { data: { applyApplicationSettings: { revision: 3 } } },
    },
    {
      document: 'mutation sendReport { sendReport { sendReportResult { errorCode } } }',
      response: { data: { sendReport: { sendReportResult: { errorCode: 'REPORT_FORMATS_STALE' } } } },
    },
    {
      document: 'query GetRefTests { __typename }',
      response: { errors: [{ message: 'Unavailable', extensions: { code: 'FEATURE_DISABLED' } }] },
    },
    {
      document: 'query GetParticipantGroupMembers { __typename }',
      response: { errors: [{ message: 'PrivateMarker', extensions: { code: 'AUTH_NOT_AUTHORIZED' } }] },
    },
    {
      document: 'mutation CreateExamSession { __typename }',
      response: { errors: [{ message: 'PrivateMarker', extensions: { code: 'GROUP_SELECTION_UNAVAILABLE' } }] },
    },
    {
      document: 'mutation CorrectParticipantGroupMember { __typename }',
      response: { data: { correctParticipantGroupMember: { errorCode: 'GROUP_FORBIDDEN' } } },
    },
  ])('invalidates capabilities on $document', async ({ document, response }) => {
    const { request, refresh, http, report } = await startOperation(document);
    request.flush(response);
    await vi.waitFor(() => expect(refresh).toHaveBeenCalledWith(true));
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it.each([
    'query GetEnabledLanguages',
    'query GetExamCreationDefaults',
    'query GetApplicationSettings',
    'mutation PreviewApplicationSettings',
    'mutation ApplyApplicationSettings',
    'mutation PreviewMailboxReview',
    'mutation ApplyMailboxReview',
    'query GetRefTestTemplates',
    'query PreviewRefTestTemplate',
    'mutation CreateRefTestTemplate',
    'mutation UpdateRefTestTemplate',
    'mutation RetireRefTestTemplate',
    'query GetParticipantGroups',
    'query GetParticipantGroupMembers',
    'mutation CreateParticipantGroup',
    'mutation RenameParticipantGroup',
    'mutation RetireParticipantGroup',
    'mutation AddParticipantGroupMember',
    'mutation CorrectParticipantGroupMember',
    'mutation UpdateRefTestDetails',
    'mutation RemoveParticipantGroupMember',
    'mutation RenewParticipantGroupMember',
    'mutation CreateRefTestsFromGroups',
    'mutation CreateExamSession',
  ])('delivers the first network failure of %s without retrying or reporting', async (operation) => {
    const { request, error, report, http } = await startOperation(`${operation} { __typename }`);
    expect(request.request.withCredentials).toBe(true);
    expect(request.request.headers.get('Cache-Control')).toBe('no-store');
    expect(request.request.headers.get('ngsw-bypass')).toBe('true');
    request.flush('Service unavailable', { status: 503, statusText: 'Unavailable' });
    expect(error).toHaveBeenCalledTimes(1);
    expect(report).not.toHaveBeenCalled();
    http.verify();
  });

  it.each(['query GetApplicationSettings', 'query PreviewRefTestTemplate', 'mutation UpdateRefTestTemplate',
    'query GetParticipantGroupMembers', 'mutation AddParticipantGroupMember', 'mutation CreateRefTestsFromGroups',
    'mutation CreateExamSession', 'mutation UpdateRefTestDetails', 'mutation PreviewMailboxReview',
    'mutation ApplyMailboxReview'])(
    'keeps %s error details private while retaining unrelated reporting', async (operation) => {
      const { request, report, http } = await startOperation(`${operation} { __typename }`);
      const failure = { errors: [{ message: 'Synthetic validation error' }] };
      request.flush(failure);
      expect(report).not.toHaveBeenCalled();
      const client = TestBed.inject(Apollo).client;
      ApolloLink.execute(
        client.link,
        { query: parse('query GetIdentityProvider { __typename }') },
        { client },
      ).subscribe();
      const identity = http.expectOne('/graphql');
      expect(identity.request.headers.has('X-RTM-Staff-Session')).toBe(false);
      identity.flush(failure);
      expectOnlySignal(report.mock.calls, 'CLIENT_OPERATION');
      http.verify();
    },
  );
});

describe('shared GraphQL SSE link', () => {
  it('loads one transport on demand and drops subscriptions cancelled during loading', async () => {
    const transport = new TestSseTransport();
    const sseClient = createTestClient(transport);
    const load = vi.fn(async () => sseClient);
    const link = lazySseLink(load);
    const client = new ApolloClient({ cache: new InMemoryCache(), link });
    const [participant, staff] = subscriptionOperations;
    expect(load).not.toHaveBeenCalled();
    const subscribe = (op: typeof participant | typeof staff) =>
      executeSubscription(link, client, op.document, op.variables).subscribe();
    subscribe(staff).unsubscribe();
    const active = [subscribe(participant), subscribe(staff)];
    try {
      await vi.waitFor(() => expect(transport.connections).toHaveLength(2));
      expect(load).toHaveBeenCalledTimes(1);
      expect(transport.activeConnections).toBe(2);
    } finally {
      active.forEach((subscription) => subscription.unsubscribe());
      client.stop();
      sseClient.dispose();
    }
    expect(transport.activeConnections).toBe(0);
  });

  it.each(subscriptionOperations)(
    'delivers multiple events for $name without completing the operation',
    async ({ field, document, variables }) => {
      const transport = new TestSseTransport();
      const visibilityDocument = new TestVisibilityDocument();
      const sseClient = createTestClient(transport);
      const link = createSseLink(sseClient, visibilityDocument);
      const client = new ApolloClient({ cache: new InMemoryCache(), link });
      const received: unknown[] = [];
      let completed = false;
      let error: unknown;
      const subscription = executeSubscription(link, client, document, variables).subscribe({
        next: (result) => received.push(result),
        error: (value) => (error = value),
        complete: () => (completed = true),
      });

      try {
        await vi.waitFor(() => expect(transport.connections).toHaveLength(1));
        const first = { data: { [field]: { update: 1 } } };
        const second = { data: { [field]: { update: 2 } } };
        transport.connections[0].send(first);
        transport.connections[0].send(second);

        await vi.waitFor(() => expect(received).toHaveLength(2));
        expect(received).toEqual([first, second]);
        expect(error).toBeUndefined();
        expect(completed).toBe(false);
        subscription.unsubscribe();
        expect(transport.connections[0].signal?.aborted).toBe(true);
        expect(transport.activeConnections).toBe(0);
      } finally {
        subscription.unsubscribe();
        client.stop();
        sseClient.dispose();
      }

      expect(transport.activeConnections).toBe(0);
      visibilityDocument.show();
      expect(transport.connections).toHaveLength(1);
    },
  );

  it('keeps one active stream and delivers events across a transient transport reconnect', async () => {
    const transport = new TestSseTransport();
    const visibilityDocument = new TestVisibilityDocument();
    const sseClient = createTestClient(transport);
    const link = createSseLink(sseClient, visibilityDocument);
    const client = new ApolloClient({ cache: new InMemoryCache(), link });
    const operation = subscriptionOperations[0];
    const received: unknown[] = [];
    let completed = false;
    const subscription = executeSubscription(
      link,
      client,
      operation.document,
      operation.variables,
    ).subscribe({
      next: (result) => received.push(result),
      complete: () => (completed = true),
    });

    try {
      await vi.waitFor(() => expect(transport.connections).toHaveLength(1));
      transport.connections[0].send({ data: { [operation.field]: { update: 1 } } });
      await vi.waitFor(() => expect(received).toHaveLength(1));
      await new Promise((resolve) => setTimeout(resolve, 0));
      transport.connections[0].close();
      await vi.waitFor(() => expect(transport.connections).toHaveLength(2));
      transport.connections[1].send({ data: { [operation.field]: { update: 2 } } });

      await vi.waitFor(() => expect(received).toHaveLength(2));
      expect(completed).toBe(false);
      expect(transport.activeConnections).toBe(1);
    } finally {
      subscription.unsubscribe();
      client.stop();
      sseClient.dispose();
    }

    expect(transport.activeConnections).toBe(0);
  });

  it('restarts on visibility and ignores completion from the replaced stream', async () => {
    const transport = new TestSseTransport();
    const visibilityDocument = new TestVisibilityDocument();
    const sseClient = createTestClient(transport);
    const link = createSseLink(sseClient, visibilityDocument);
    const client = new ApolloClient({ cache: new InMemoryCache(), link });
    const operation = subscriptionOperations[0];
    const received: unknown[] = [];
    let completed = false;
    const subscription = executeSubscription(
      link,
      client,
      operation.document,
      operation.variables,
    ).subscribe({
      next: (result) => received.push(result),
      complete: () => (completed = true),
    });

    try {
      await vi.waitFor(() => expect(transport.connections).toHaveLength(1));
      transport.connections[0].send({ data: { [operation.field]: { update: 1 } } });
      await vi.waitFor(() => expect(received).toHaveLength(1));

      visibilityDocument.show();
      await vi.waitFor(() => expect(transport.connections).toHaveLength(2));
      expect(transport.connections[0].signal?.aborted).toBe(true);
      expect(transport.activeConnections).toBe(1);
      expect(completed).toBe(false);
      transport.connections[1].send({ data: { [operation.field]: { update: 2 } } });

      await vi.waitFor(() => expect(received).toHaveLength(2));
      expect(completed).toBe(false);
    } finally {
      subscription.unsubscribe();
      client.stop();
      sseClient.dispose();
    }

    expect(transport.activeConnections).toBe(0);
    visibilityDocument.show();
    expect(transport.connections).toHaveLength(2);
  });

  it.each([
    {
      name: 'session-lock completion',
      operation: subscriptionOperations[3],
      result: { data: { refTestSessionLock: { status: 'BLOCKED' } } },
    },
    {
      name: 'authorization error',
      operation: subscriptionOperations[1],
      result: { errors: [{ message: 'The subscription permission is no longer available.' }] },
    },
  ])('preserves terminal $name without retrying', async ({ operation, result }) => {
    const transport = new TestSseTransport();
    const visibilityDocument = new TestVisibilityDocument();
    const sseClient = createTestClient(transport);
    const link = createSseLink(sseClient, visibilityDocument);
    const client = new ApolloClient({ cache: new InMemoryCache(), link });
    const received: unknown[] = [];
    let completed = false;
    const subscription = executeSubscription(
      link,
      client,
      operation.document,
      operation.variables,
    ).subscribe({
      next: (value) => received.push(value),
      complete: () => (completed = true),
    });

    try {
      await vi.waitFor(() => expect(transport.connections).toHaveLength(1));
      transport.connections[0].send(result);
      transport.connections[0].complete();

      await vi.waitFor(() => expect(completed).toBe(true));
      expect(received).toEqual([result]);
      expect(transport.connections).toHaveLength(1);
    } finally {
      subscription.unsubscribe();
      client.stop();
      sseClient.dispose();
    }

    expect(transport.activeConnections).toBe(0);
  });
});
