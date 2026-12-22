import { computed, inject, Service } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { timer } from 'rxjs';
import { grantsAccess } from './organizer-session';
import { Auth } from './auth';

@Service()
export class PermissionsService {
  private readonly auth = inject(Auth);

  readonly permissions = computed(() => {
    const state = this.auth.authenticationState();
    if (state.status === 'checking') return undefined;
    return state.status === 'authenticated' ? state.permissions : [];
  });

  constructor() {
    // Refresh only an active session. A transient failure requires explicit retry.
    timer(60_000, 60_000).pipe(takeUntilDestroyed()).subscribe(() => this.refresh());
  }

  refresh(): void {
    this.auth.refreshPermissions();
  }

  /**
   * Returns true if the current user has the given permission.
   * Returns false while permissions are still loading (undefined).
   * Superadmin bypasses all checks. Namespace wildcards (e.g. ref-tests:*) are respected.
   */
  hasPermission(permission: string): boolean {
    const perms = this.permissions();
    return !!perms && grantsAccess(perms, permission);
  }
}
