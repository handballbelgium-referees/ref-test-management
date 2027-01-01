import { inject } from '@angular/core';
import { type CanActivateFn, type Navigation, Router } from '@angular/router';
import { catchError, defaultIfEmpty, filter, from, map, of, switchMap, take, timeout } from 'rxjs';
import { Auth } from '../services/auth';

// A child can start after its parent has already finished. Mark a navigation
// joining startup too, so its children do not start a second verification.
const checks = new WeakMap<Navigation, Promise<boolean> | null>();

/**
 * Angular subscribes to sibling guards concurrently. Each must wait for verified
 * access, even if a mounted form still retains its last viewer and permissions.
 */
export function guardStatus(auth: Auth, router: Router) {
  const navigation = router.currentNavigation();
  if (navigation && !checks.has(navigation)) {
    checks.set(navigation, auth.session?.phase() === 'ready' ? auth.session.verify() : null);
  }
  const check = navigation && checks.get(navigation);
  const state = check ? from(check).pipe(
    switchMap(verified => verified ? auth.authenticationState$ : of({ status: 'error' } as const)),
  ) : auth.authenticationState$;
  return state.pipe(
    map(({ status }) => {
      // A replayed authenticated status can precede the signal update on return.
      if (auth.session?.phase() === 'checking') return 'checking';
      if (status === 'authenticated' && auth.session && !auth.session.fresh()) {
        return auth.session.phase() === 'checking' ? 'checking' : 'error';
      }
      if (status === 'unauthenticated' && auth.session?.phase() !== 'anonymous') return 'error';
      return status;
    }),
    filter(status => status !== 'checking'),
    take(1),
    timeout(15_000),
    defaultIfEmpty('error' as const),
    catchError(() => of('error' as const)),
  );
}

export const authGuard: CanActivateFn = (_route, _state) => {
  const authService = inject(Auth);
  const router = inject(Router);

  return guardStatus(authService, router).pipe(
    map((status) => {
      if (status === 'authenticated') {
        return true;
      }

      if (status === 'unauthenticated') {
        authService.login();
        return false;
      }

      return router.parseUrl('/');
    }),
  );
};
