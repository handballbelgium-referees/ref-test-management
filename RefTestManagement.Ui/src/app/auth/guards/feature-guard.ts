import { inject, Injector } from '@angular/core';
import { toObservable } from '@angular/core/rxjs-interop';
import { CanActivateFn, Router } from '@angular/router';
import { catchError, filter, first, from, map, of, switchMap, timeout } from 'rxjs';
import type { FeatureAction } from '../../services/feature-capabilities';

/** Add after authentication and permission guards on optional staff routes only. */
export function featureGuard(action: FeatureAction): CanActivateFn {
  return (route) => {
    const injector = inject(Injector);
    const router = inject(Router);
    const id = action === 'StaffQuestionReview' && route.parent?.paramMap.get('id');
    const denied = router.createUrlTree(id ? ['/ref-tests', id, 'details'] : ['/']);
    return from(import('../../services/feature-capabilities')).pipe(
      switchMap(({ FeatureCapabilities }) => {
        const capabilities = injector.get(FeatureCapabilities);
        return from(capabilities.refresh()).pipe(
          switchMap(() => capabilities.status() === 'loading'
            ? toObservable(capabilities.status, { injector })
            : of(capabilities.status())),
          filter((state) => state !== 'loading'),
          first(),
          map((state) => state === 'ready' && capabilities.has(action) ? true : denied),
        );
      }),
      timeout({ first: 15_000, with: () => of(denied) }),
      catchError(() => of(denied)),
    );
  };
}
