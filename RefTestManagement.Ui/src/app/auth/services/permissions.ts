import { computed, inject, Service, signal } from '@angular/core';
import { Permissions } from '../models/permissions';
import { StaffSession } from './staff-session';

@Service()
export class PermissionsService {
  private readonly session = inject(StaffSession);
  private readonly mailboxReviewDenied = signal(false);

  // A grant snapshot belongs to the verified viewer. Access to mounted UI and
  // the network is separately suspended until a pending check succeeds.
  readonly permissions = computed(() => {
    const viewer = this.session.viewer();
    if (viewer) return this.mailboxReviewDenied()
      ? viewer.grants.filter(grant => grant !== Permissions.Privacy.ReviewMailbox)
      : viewer.grants;
    return this.session.phase() === 'checking' ? undefined : [];
  });

  /** Refresh identity and permissions together after a role change. */
  refresh(): void {
    void this.session.verify();
  }

  /** A live refusal outranks a cached grant, even when unrelated permissions change. */
  denyMailboxReview(): void {
    if (!this.mailboxReviewDenied()) {
      this.mailboxReviewDenied.set(true);
      // One document owns one sign-in. Within it, only a verified absence
      // followed by a new explicit grant can restore access.
      const stop = this.session.onReady(() => {
        const grants = this.session.viewer()?.grants;
        if (grants && !grants.includes(Permissions.Privacy.ReviewMailbox)) {
          stop();
          this.mailboxReviewDenied.set(false);
        }
      });
    }
    this.refresh();
  }

  /**
   * Returns true if the current user has the given permission.
   * Returns false while permissions are still loading (undefined).
   * Mailbox review requires an explicit grant even for superadmins and wildcard holders.
   */
  hasPermission(permission: string): boolean {
    const perms = this.permissions();
    if (!perms) return false;
    if (permission.toLowerCase() === Permissions.Privacy.ReviewMailbox) {
      return perms.includes(Permissions.Privacy.ReviewMailbox);
    }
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
