import { inject, Injector } from '@angular/core';
import { toObservable } from '@angular/core/rxjs-interop';
import { CanActivateFn, Router } from '@angular/router';
import { catchError, filter, first, from, map, of, switchMap, timeout } from 'rxjs';
import type { FeatureAction } from '../../services/feature-capabilities';
import { Auth } from '../services/auth';
import { guardStatus } from './auth-guard';

/** Add after authentication and permission guards on optional staff routes only. */
export function featureGuard(action: FeatureAction): CanActivateFn {
  return (route) => {
    const injector = inject(Injector);
    const auth = inject(Auth);
    const router = inject(Router);
    const id = action === 'StaffQuestionReview' && route.parent?.paramMap.get('id');
    const home = router.createUrlTree(['/']);
    const denied = id ? router.createUrlTree(['/ref-tests', id, 'details']) : home;
    return guardStatus(auth, router).pipe(
      switchMap(status => {
        if (status !== 'authenticated') return of(home);
        const lifetime = auth.session?.lifetime;
        const current = () => !lifetime?.aborted && auth.session?.fresh() !== false;
        return from(import('../../services/feature-capabilities')).pipe(
          switchMap(({ FeatureCapabilities }) => {
            if (!current()) return of(home);
            const capabilities = injector.get(FeatureCapabilities);
            return from(capabilities.refresh()).pipe(
              switchMap(() => capabilities.status() === 'loading'
                ? toObservable(capabilities.status, { injector })
                : of(capabilities.status())),
              filter(state => state !== 'loading'),
              first(),
              map(state => {
                if (!current()) return home;
                return state === 'ready' && capabilities.has(action) ? true : denied;
              }),
            );
          }),
        );
      }),
      timeout(15_000),
      catchError(() => of(home)),
    );
  };
}
