import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { FactoryProvider, LOCALE_ID } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ApolloClient, ApolloLink, InMemoryCache } from '@apollo/client';
import { Apollo } from 'apollo-angular';
import { parse } from 'graphql';
import { createClient } from 'graphql-sse';
import { of } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { appConfig, createSseLink, lazySseLink } from './app.config';
import { ErrorReporter } from './services/error-reporter';
import { FeatureCapabilities } from './services/feature-capabilities';
import { LanguageConfig } from './services/language-config';
import {
  GetParticipantGroupMembersGQL, GetRefTestTemplatesGQL, RetireRefTestTemplateGQL, UpdateRefTestDetailsGQL,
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

  function privateTransport() {
    const report = vi.fn();
    const refresh = vi.fn().mockResolvedValue(undefined);
    TestBed.configureTestingModule({
      providers: [
        ...appConfig.providers,
        provideHttpClientTesting(),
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
    return { http, report, refresh };
  }

  function startOperation(document: string) {
    const { http, report, refresh } = privateTransport();
    const client = TestBed.inject(Apollo).client;
    const error = vi.fn();
    ApolloLink.execute(client.link, { query: parse(document) }, { client }).subscribe({ error });
    return { http, request: http.expectOne('/graphql'), report, error, refresh };
  }

  it.each(['CreateRefTests', 'CreateRefTestsFromGroups', 'CreateExamSession', 'AddParticipantGroupMember'])(
    'surfaces a dropped %s response once without replaying the submission', name => {
      const { request, error, report, http } = startOperation(`mutation ${name} { __typename }`);
      expect(request.request.headers.get('Cache-Control')).toBe('no-store');
      expect(request.request.headers.get('ngsw-bypass')).toBe('true');
      request.error(new ProgressEvent('error'));
      expect(error).toHaveBeenCalledOnce();
      expect(report).not.toHaveBeenCalled();
      http.verify();
    },
  );

  it.each(['received', 'dropped'])('sends one private participant edit when the response is %s', async outcome => {
    const { http, report } = privateTransport();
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

    const request = http.expectOne(req => req.method === 'POST' && req.url === '/graphql' &&
      req.body.operationName === 'UpdateRefTestDetails');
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
    const { request, report, refresh, http } = startOperation('query GetParticipantGroups { __typename }');
    request.flush('PrivateMarker', { status: 403, statusText: 'Forbidden' });
    await vi.waitFor(() => expect(refresh).toHaveBeenCalledWith(true));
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
    const request = http.expectOne('/graphql');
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
      document: 'query StaffLookup { __typename }',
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
    const { request, refresh, http } = startOperation(document);
    request.flush(response);
    await vi.waitFor(() => expect(refresh).toHaveBeenCalledWith(true));
    expect(refresh).toHaveBeenCalledTimes(1);
    http.verify();
  });

  it.each([
    'query GetEnabledLanguages',
    'query GetExamCreationDefaults',
    'query GetApplicationSettings',
    'mutation PreviewApplicationSettings',
    'mutation ApplyApplicationSettings',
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
  ])('delivers the first network failure of %s without retrying or reporting', (operation) => {
    const { request, error, report, http } = startOperation(`${operation} { __typename }`);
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
    'mutation CreateExamSession', 'mutation UpdateRefTestDetails'])(
    'keeps %s error details private while retaining unrelated reporting', (operation) => {
      const { request, report, http } = startOperation(`${operation} { __typename }`);
      const failure = { errors: [{ message: 'Synthetic validation error' }] };
      request.flush(failure);
      expect(report).not.toHaveBeenCalled();
      const client = TestBed.inject(Apollo).client;
      ApolloLink.execute(
        client.link,
        { query: parse('query OrdinaryQuery { __typename }') },
        { client },
      ).subscribe();
      http.expectOne('/graphql').flush(failure);
      expect(report).toHaveBeenCalledWith('graphql:OrdinaryQuery', expect.any(Error));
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
