import { inject, Service, signal } from '@angular/core';
import { Router, UrlTree } from '@angular/router';

const organizerPath = /^\/(?:audit-logs|ref-tests(?:\/create|\/[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}(?:\/(?:details|questions))?)?)$/i;

/** One transient navigation only. Never persist a participant or privacy URL. */
@Service()
export class RecoveryDestination {
  private readonly router = inject(Router);
  private readonly pending = signal<UrlTree | null>(null);
  private readonly refused = signal(false);
  readonly accessDenied = this.refused.asReadonly();
  readonly destination = this.pending.asReadonly();

  parse(url: string): UrlTree | null {
    const path = url.split(/[?#]/, 1)[0];
    if (organizerPath.test(path)) return this.router.parseUrl(path);

    // RefTest links from both the list and the audit log encode the eight-byte
    // type prefix followed by a 16-byte GUID as unpadded URL-safe base64.
    const node = /^\/ref-tests\/([A-Za-z0-9_-]{32})(?:\/(?:details|questions))?$/.exec(path)?.[1];
    if (!node || !atob(node.replace(/-/g, '+').replace(/_/g, '/')).startsWith('RefTest:')) return null;
    return this.router.parseUrl(path);
  }

  remember(url: string): void {
    this.refused.set(false);
    this.pending.set(this.parse(url));
  }

  deny(): void {
    this.pending.set(null);
    this.refused.set(true);
  }

  clear(): void {
    this.refused.set(false);
    this.pending.set(null);
  }

  resume(): void {
    const target = this.pending();
    this.clear();
    if (target) void this.router.navigateByUrl(target, { replaceUrl: true });
  }
}
