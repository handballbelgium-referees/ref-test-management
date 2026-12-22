import { inject } from '@angular/core';
import { type CanActivateFn, Router } from '@angular/router';
import { filter, map, take } from 'rxjs';
import { RecoveryDestination } from '../services/recovery-destination';
import { Auth } from '../services/auth';

export const authGuard: CanActivateFn = (_route, target) => {
  const authService = inject(Auth);
  const recovery = inject(RecoveryDestination);
  const router = inject(Router);

  return authService.authenticationState$.pipe(
    filter((state) => state.status !== 'checking'),
    take(1),
    map((state) => {
      if (state.status === 'authenticated') {
        return true;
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
