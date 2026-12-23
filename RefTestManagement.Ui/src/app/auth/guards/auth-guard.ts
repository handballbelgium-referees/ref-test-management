import { inject } from '@angular/core';
import { type CanActivateFn, Router } from '@angular/router';
import { filter, map, take } from 'rxjs';
import { RecoveryDestination } from '../services/recovery-destination';
import { Auth } from '../services/auth';

export const authGuard: CanActivateFn = (_route, target) => {
  const authService = inject(Auth);
  const recovery = inject(RecoveryDestination);
  const router = inject(Router);

  const history = router.currentNavigation()?.trigger === 'popstate';
  return authService.authenticationState$.pipe(
    filter((state) => state.status !== 'checking'),
    take(1),
    map((state) => {
      if (state.status === 'authenticated') {
        // Browser history can point to an organizer route owned by the prior subject.
        return authService.acceptsNavigation(history) || router.parseUrl('/');
      }

      if (state.status === 'unauthenticated') {
        authService.login(target.url);
        return false;
      }

      if (state.status === 'error') recovery.remember(target.url);
      else recovery.clear();
      return router.parseUrl('/');
    }),
  );
};
