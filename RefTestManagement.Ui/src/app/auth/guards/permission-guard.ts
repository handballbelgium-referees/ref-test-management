import { toObservable } from '@angular/core/rxjs-interop';
import { inject, Injector } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { catchError, filter, first, map, of, switchMap, timeout } from 'rxjs';
import { Auth } from '../services/auth';
import { PermissionsService } from '../services/permissions';
import { guardStatus } from './auth-guard';

/**
 * Creates a route guard that checks whether the current user has the given permission.
 * Waits for permissions to finish loading before evaluating, then redirects to `/` if
 * the user lacks the required permission.
 * A retained grant alone never authorizes navigation while the session is locked.
 */
export function permissionGuard(permission: string): CanActivateFn {
  return () => {
    const auth = inject(Auth);
    const permissionsService = inject(PermissionsService);
    const injector = inject(Injector);
    const router = inject(Router);
    const denied = router.createUrlTree(['/']);
    const check = () => auth.session?.fresh() !== false && permissionsService.hasPermission(permission)
      ? true : denied;

    return guardStatus(auth, router).pipe(
      switchMap(status => {
        if (status !== 'authenticated') return of(denied);
        if (permissionsService.permissions() != null) return of(check());
        return toObservable(permissionsService.permissions, { injector }).pipe(
          filter(grants => grants != null),
          first(),
          map(check),
        );
      }),
      timeout(15_000),
      catchError(() => of(denied)),
    );
  };
}
