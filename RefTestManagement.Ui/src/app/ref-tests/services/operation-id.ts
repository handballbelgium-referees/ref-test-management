import { HttpHeaders } from '@angular/common/http';
import { ApolloLink } from '@apollo/client';
import { from, switchMap, tap } from 'rxjs';

const writes = new Set([
  'CreateRefTests', 'ExtendRefTestTime', 'SendRefTestInvitations', 'SendRefTestResults', 'sendReport',
]);

/** Retain only an input digest and a random key in memory after an uncertain response. */
export function operationIdLink(unknownOutcome: () => void): ApolloLink {
  const pending = new Map<string, string>();
  return new ApolloLink((operation, forward) => {
    if (!writes.has(operation.operationName ?? '')) return forward(operation);
    const bytes = new TextEncoder().encode(JSON.stringify([operation.operationName, operation.variables]));
    return from(crypto.subtle.digest('SHA-256', bytes)).pipe(
      switchMap((digest) => {
        const input = new Uint8Array(digest).join('.');
        const id = pending.get(input) ?? Date.now() + '.' + crypto.randomUUID();
        pending.set(input, id);
        const headers = operation.getContext().headers ?? {};
        const current = headers instanceof HttpHeaders ? headers : new HttpHeaders(headers);
        operation.setContext({ headers: current.set('Idempotency-Key', id) });
        return forward(operation).pipe(tap({
          next: (result) => {
            if (!result.errors?.length && pending.get(input) === id) pending.delete(input);
          },
          error: unknownOutcome,
        }));
      }),
    );
  });
}
