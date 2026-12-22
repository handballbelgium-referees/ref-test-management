import { Service, inject } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, map, of, startWith, Subject, switchMap } from 'rxjs';
import { GetIdentityProviderGQL } from '../../../graphql/generated';

// Scope the lookup to the page so reopening a policy after a cutover fetches fresh data.
@Service()
export class IdentityProviderConfig {
  private readonly query = inject(GetIdentityProviderGQL);
  private readonly reload = new Subject<void>();

  readonly name = toSignal(
    this.reload.pipe(
      startWith(undefined),
      switchMap(() =>
        this.query.fetch({ fetchPolicy: 'no-cache' }).pipe(
          map(({ data, error }) => {
            const name = data?.identityProvider;
            return !error && (name === 'Auth0' || name === 'Keycloak') ? name : null;
          }),
          catchError(() => of(null)),
          startWith(undefined),
        ),
      ),
    ),
  );

  retry(): void {
    this.reload.next();
  }
}
