import { HttpHeaders } from '@angular/common/http';
import { ApolloLink, InMemoryCache } from '@apollo/client';
import { getMainDefinition } from '@apollo/client/utilities';
import { Kind, print } from 'graphql';
import { createClient } from 'graphql-sse';
import { concatMap, dematerialize, materialize, Observable, of, Subscription, tap, throwError } from 'rxjs';
import { StaffSession } from './staff-session';

// Classification controls client routing only. The API independently enforces
// cookie binding and field policies without trusting client operation names.
export const publicOperations: Readonly<Record<string, readonly string[]>> = {
  query: [
    'GetEnabledLanguages', 'GetIdentityProvider', 'GetPrivacyNotice',
    'GetRefTestByToken', 'GetScoreConfiguration', 'getResultsEmailDelayMinutes',
  ],
  mutation: [
    'AcceptPrivacyNotice', 'CompleteRefTest', 'ConfirmPersonalDataExport',
    'ConfirmPrivacyWithdrawal', 'CreateRefTestSession', 'RequestPersonalDataExport',
    'RequestPrivacyWithdrawal', 'SaveRefTestProgress', 'StartRefTest',
    'WithdrawConsent',
  ],
  subscription: [
    'RefTestSessionLock', 'RefTestTimeExtended',
  ],
};

export const staffOperations: Readonly<Record<string, readonly string[]>> = {
  query: [
    'GetApplicationSettings', 'GetAuditLogs', 'GetExamCreationDefaults',
    'GetExamSession', 'GetExamSessionResults', 'GetExamSessions',
    'GetParticipantGroupMembers', 'GetParticipantGroups', 'GetPublicationDefaults',
    'GetQuestionsByNumber', 'GetRefTestById', 'GetRefTestEditability',
    'GetRefTestTemplates', 'GetRefTestTitles', 'GetRefTests',
    'GetRefTestsAllCounts', 'PreviewExamSessionPublication', 'PreviewRefTestPublication',
    'PreviewRefTestTemplate', 'SearchQuestionsByNumber',
  ],
  mutation: [
    'AddExamSessionEntries', 'AddParticipantGroupMember', 'ApplyApplicationSettings',
    'ApplyMailboxReview', 'ApproveRefTests', 'CorrectParticipantGroupMember', 'CreateExamSession',
    'CreateParticipantGroup', 'CreateRefTestTemplate', 'CreateRefTests',
    'CreateRefTestsFromGroups', 'DeleteRefTests', 'ExtendRefTestTime',
    'PreviewApplicationSettings', 'PreviewMailboxReview', 'PublishExamSessionResults', 'PublishRefTestResults',
    'RegenerateRefTestToken', 'RejectRefTests', 'RemoveParticipantGroupMember',
    'RenameParticipantGroup', 'RenewParticipantGroupMember', 'RescheduleExamSession',
    'RescheduleRefTest', 'ResetRefTests', 'RetireParticipantGroup',
    'RetireRefTestTemplate', 'RetryExamSessionEntries', 'ReviveRefTests',
    'SendRefTestInvitations', 'SendRefTestResults', 'UpdateRefTestConfiguration',
    'UpdateRefTestDetails', 'UpdateRefTestNotificationSettings', 'UpdateRefTestTemplate',
    'sendReport',
  ],
  subscription: [
    'ExamSessionsInvalidated', 'RefTestUpdated', 'RefTestsUpdated',
  ],
};

export function operationAudience(name: string, kind: string): 'staff' | 'public' | undefined {
  if (publicOperations[kind]?.includes(name)) return 'public';
  if (staffOperations[kind]?.includes(name)) return 'staff';
  return undefined;
}

export function audience(operation: ApolloLink.Operation) {
  const definition = getMainDefinition(operation.query);
  return definition.kind === Kind.OPERATION_DEFINITION
    ? operationAudience(operation.operationName ?? '', definition.operation) : undefined;
}

const publicFields = new Set([
  'enabledLanguages', 'identityProvider', 'privacyNotice', 'refTestByToken', 'scoreConfiguration',
  'resultsEmailDelayMinutes', 'refTestTimeExtended', 'refTestSessionLock',
  'acceptPrivacyNotice', 'completeRefTest', 'confirmPersonalDataExport', 'confirmPrivacyWithdrawal',
  'createRefTestSession', 'requestPersonalDataExport', 'requestPrivacyWithdrawal', 'saveRefTestProgress',
  'startRefTest', 'withdrawConsent', '__typename',
]);

/** Evict every argument variant and optimistic layer without refetching old watches. */
export function clearStaffCache(cache: InMemoryCache): void {
  const state = cache.extract(true);
  for (const id of ['ROOT_QUERY', 'ROOT_MUTATION', 'ROOT_SUBSCRIPTION']) {
    const fields = new Set(Object.keys(state[id] ?? {}).map(key => key.split(/[(:]/, 1)[0]));
    for (const fieldName of fields) {
      if (!publicFields.has(fieldName)) cache.evict({ id, fieldName, broadcast: false });
    }
  }
  // Fragment writes can retain entities independently of any query root.
  for (const [id, row] of Object.entries(state)) {
    if (row?.__typename === 'RefTest' || row?.__typename === 'AuditLog' || row?.__typename === 'ExamSession') {
      cache.evict({ id, broadcast: false });
    }
  }
  cache.gc();
}

export class StaffRequestInterrupted extends Error {
  constructor() { super('Staff operation interrupted'); }
}

interface Owner {
  lifetime: AbortSignal;
  grants: string[];
}

function current(session: StaffSession, owner: Owner): boolean {
  return !owner.lifetime.aborted && owner.lifetime === session.lifetime &&
    owner.grants === session.viewer()?.grants;
}

/** Capture ownership before any asynchronous capability lookup, retry or write. */
export function staffSessionLink(session: StaffSession, cache: InMemoryCache): ApolloLink {
  session.onRetire(() => clearStaffCache(cache));
  return new ApolloLink((operation, forward) => {
    const mode = audience(operation);
    if (mode === 'public') return forward(operation);
    if (!mode) return throwError(() => new StaffRequestInterrupted());
    const viewer = session.viewer();
    const kind = getMainDefinition(operation.query);
    const write = kind.kind === Kind.OPERATION_DEFINITION && kind.operation === 'mutation';
    const stream = kind.kind === Kind.OPERATION_DEFINITION && kind.operation === 'subscription';
    if (!viewer || !session.fresh()) {
      if (write) session.notice.set('notSent');
      return throwError(() => new StaffRequestInterrupted());
    }
    const owner: Owner = { lifetime: session.lifetime, grants: viewer.grants };
    operation.setContext({ staffOwner: owner });

    return new Observable(observer => {
      let request: Subscription | undefined;
      const interrupt = () => {
        if (observer.closed) return;
        if (write && session.phase() !== 'retired') {
          session.notice.set(operation.getContext()['staffSent'] ? 'uncertain' : 'notSent');
        }
        if (stream) observer.complete();
        else observer.error(new StaffRequestInterrupted());
      };
      const start = (allowed: boolean) => {
        if (observer.closed) return;
        if (!allowed || !current(session, owner) || !session.fresh()) return interrupt();
        request = forward(operation).subscribe({
          next: value => {
            if (current(session, owner)) observer.next(value);
            else interrupt();
          },
          error: (error: unknown) => {
            if (!current(session, owner)) return interrupt();
            session.refused(error);
            if (!current(session, owner)) return interrupt();
            if (write && operation.getContext()['staffSent']) session.notice.set('uncertain');
            observer.error(error);
          },
          complete: () => current(session, owner) ? observer.complete() : interrupt(),
        });
      };
      const context = operation.getContext();
      const signal: AbortSignal | undefined = context['privateSignal'] ?? context['templateSignal'];
      // Apollo mutations settle on data or error. A silent completion here can
      // leave an optimistic layer, a loading state and a pending promise.
      if (signal?.aborted || owner.lifetime.aborted) return interrupt();
      signal?.addEventListener('abort', interrupt, { once: true });
      owner.lifetime.addEventListener('abort', interrupt, { once: true });
      if (write) void session.beforeWrite().then(start, interrupt);
      else start(true);
      return () => {
        signal?.removeEventListener('abort', interrupt);
        owner.lifetime.removeEventListener('abort', interrupt);
        request?.unsubscribe();
      };
    });
  });
}

/** Last check on each physical request, including retries. */
export function staffDispatchLink(session: StaffSession): ApolloLink {
  return new ApolloLink((operation, forward) => {
    const context = operation.getContext();
    const owner: Owner | undefined = context['staffOwner'];
    if (!owner) return audience(operation) === 'public'
      ? forward(operation) : throwError(() => new StaffRequestInterrupted());
    const signal: AbortSignal | undefined = context['privateSignal'] ?? context['templateSignal'];
    if (!current(session, owner) || !session.fresh() || signal?.aborted) {
      return throwError(() => new StaffRequestInterrupted());
    }
    let headers: HttpHeaders = context['headers'] instanceof HttpHeaders ? context['headers'] : new HttpHeaders();
    for (const [name, value] of Object.entries(session.headers())) headers = headers.set(name, value);
    operation.setContext({ headers, staffSent: true });
    // Preserve event order across a routine check. A mismatched proof or outage
    // aborts the outer subscription before a result reaches policy hooks or Apollo.
    return forward(operation).pipe(
      tap({ error: (error: unknown) => {
        // A definitive refusal must retire the owner even if the outstanding
        // probe later times out. Other replies remain behind that probe.
        if (session.phase() === 'checking' && current(session, owner)) session.refused(error);
      } }),
      materialize(),
      concatMap(notification => {
        if (session.phase() !== 'checking') return of(notification);
        return new Observable<typeof notification>(observer => session.onReady(() => {
          if (current(session, owner)) observer.next(notification);
          observer.complete();
        }));
      }),
      dematerialize(),
    );
  });
}

/** Each staff stream belongs to one verified request lifetime. Participant streams
 * retain their independent reconnect policy and continue during staff sign-out. */
export function staffStreamLink(session: StaffSession): ApolloLink {
  return new ApolloLink(operation => new Observable(observer => {
    const owner: Owner = operation.getContext()['staffOwner'];
    const client = createClient({
      url: '/graphql',
      credentials: 'include',
      headers: () => {
        if (!current(session, owner) || !session.fresh()) throw new StaffRequestInterrupted();
        return session.headers();
      },
      retryAttempts: 0,
    });
    const dispose = client.subscribe<Record<string, unknown>, Record<string, unknown>>({ query: print(operation.query), variables: operation.variables }, {
      next: value => observer.next(value),
      complete: () => observer.complete(),
      error: (error: unknown) => {
        if (current(session, owner) && error && typeof error === 'object' && 'response' in error) {
          session.refused(error.response);
        }
        observer.error(error);
      },
    });
    return () => {
      dispose();
      void client.dispose();
    };
  }));
}

/** Suspend a read-only watch while hidden. A fresh verification can reopen it
 * only for the same grants. Feature admission runs again on every resubscribe. */
export function resumeStaffStreams(session: StaffSession): ApolloLink {
  return new ApolloLink((operation, forward) => {
    if (!staffOperations['subscription'].includes(operation.operationName ?? '')) return forward(operation);
    return new Observable(observer => {
      const grants = session.viewer()?.grants;
      let active: Subscription | undefined;
      const start = () => {
        if (observer.closed || active) return;
        if (!grants || grants !== session.viewer()?.grants) return observer.complete();
        active = forward(operation).subscribe({
          next: value => observer.next(value),
          error: (error: unknown) => observer.error(error),
          complete: () => observer.complete(),
        });
      };
      const suspend = session.onSuspend(() => { active?.unsubscribe(); active = undefined; });
      const resume = session.onReady(start);
      const retire = session.onRetire(() => observer.complete());
      if (session.fresh()) start();
      return () => {
        active?.unsubscribe();
        suspend();
        resume();
        retire();
      };
    });
  });
}
