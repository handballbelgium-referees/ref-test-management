import { HttpClient } from '@angular/common/http';
import { inject, Service } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, distinctUntilChanged, merge, of, startWith, Subject, switchMap, timer } from 'rxjs';
import { Permissions } from '../models/permissions';
import { Auth } from './auth';

@Service()
export class PermissionsService {
  private readonly _http = inject(HttpClient);
  private readonly _auth = inject(Auth);

  private readonly _refresh$ = new Subject<void>();

  private readonly _fetch$ = this._http
    .get<string[]>('/Account/Permissions', {
      headers: { 'Cache-Control': 'no-store', 'ngsw-bypass': 'true' },
    })
    .pipe(catchError(() => of([] as string[])));

  readonly permissions = toSignal(
    this._auth.isAuthenticated$.pipe(
      // Keep manual refresh inside the authentication scope. Logging out or changing
      // identities must cancel both the scheduled request and any manual request.
      switchMap((authenticated) =>
        authenticated
          ? merge(timer(0, 60_000), this._refresh$).pipe(
              switchMap(() => this._fetch$),
              startWith(undefined),
            )
          : of([] as string[]),
      ),
      distinctUntilChanged((a, b) =>
        a === b || (!!a && !!b && a.length === b.length && a.every((grant, i) => grant === b[i])),
      ),
    ),
  );

  /**
   * Forces a re-fetch of permissions from the server.
   * Call this after a token refresh or role change.
   */
  refresh(): void {
    this._refresh$.next();
  }

  /**
   * Returns true if the current user has the given permission.
   * Returns false while permissions are still loading (undefined).
   * Superadmin bypasses all checks. Namespace wildcards (e.g. ref-tests:*) are respected.
   */
  hasPermission(permission: string): boolean {
    const perms = this.permissions();
    if (!perms) return false;
    if (perms.includes(Permissions.Superadmin)) return true;
    if (perms.includes(permission)) return true;

    const colonIdx = permission.indexOf(':');
    if (colonIdx > 0) {
      const ns = permission.slice(0, colonIdx);
      if (perms.includes(`${ns}:*`)) return true;
    }

    return false;
  }
}
