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
    return organizerPath.test(path) ? this.router.parseUrl(path) : null;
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
