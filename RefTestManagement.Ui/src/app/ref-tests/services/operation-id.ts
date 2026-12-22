import { HttpHeaders } from '@angular/common/http';
import { ApolloLink } from '@apollo/client';
import { finalize, from, switchMap, tap, throwError } from 'rxjs';
import { OperationRecovery, writes } from './operation-recovery';

export function operationIdLink(recovery: OperationRecovery, unknownOutcome: () => void): ApolloLink {
  const active = new Set<string>();
  return new ApolloLink((operation, forward) => {
    const name = operation.operationName;
    if (!name || !Object.hasOwn(writes, name)) return forward(operation);
    const kind = writes[name as keyof typeof writes];
    if (active.has(kind)) return throwError(() => new Error('Operation already in progress'));
    active.add(kind);
    return from(recovery.acquire(kind, operation.client)).pipe(
      switchMap((key) => {
        const headers = operation.getContext()['headers'] ?? {};
        const current = headers instanceof HttpHeaders ? headers : new HttpHeaders(headers);
        operation.setContext({
          uri: '/graphql?requireOperationKey=true',
          headers: current.set('Idempotency-Key', key),
        });
        return forward(operation).pipe(tap({
          next: (result) => {
            if (result.errors?.length || !result.data) unknownOutcome();
            else recovery.release(kind, key);
          },
        }));
      }),
      tap({ error: unknownOutcome }),
      finalize(() => active.delete(kind)),
    );
  });
}
