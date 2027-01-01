import { computed, inject, Service } from '@angular/core';
import { Permissions } from '../models/permissions';
import { StaffSession } from './staff-session';

@Service()
export class PermissionsService {
  private readonly session = inject(StaffSession);
  // A grant snapshot belongs to the verified viewer. Access to mounted UI and
  // the network is separately suspended until a pending check succeeds.
  readonly permissions = computed(() => {
    const viewer = this.session.viewer();
    if (viewer) return viewer.grants;
    return this.session.phase() === 'checking' ? undefined : [];
  });

  /** Refresh identity and permissions together after a role change. */
  refresh(): void {
    void this.session.verify();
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
