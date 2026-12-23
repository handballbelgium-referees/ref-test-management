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

  private readonly storageKey = 'organizer-return';
  private generation = 0;

  /** No account data or draft is persisted. Only the matching sign-in may return once. */
  prepareReturn(win: Window, url: string, evidence?: string): string {
    this.cancelReturn(win);
    const path = this.parse(url)?.toString();
    if (!evidence || !path) return '/';
    try {
      const attempt = win.crypto.randomUUID();
      win.sessionStorage.setItem(this.storageKey, JSON.stringify({
        version: 2, attempt, path, evidence, expires: Date.now() + 600_000,
      }));
      return '/?organizerReturn=' + attempt;
    } catch {
      return '/';
    }
  }

  takeReturn(win: Window | null) {
    if (!win) return;
    try {
      const raw = win.sessionStorage.getItem(this.storageKey);
      if (!raw) return;
      const attempt = new URLSearchParams(win.location.search).get('organizerReturn');
      const item = JSON.parse(raw);
      const current = Number.isFinite(item?.expires) && item.expires > Date.now();
      const landing = win.location.pathname === '/' && !!attempt;
      // An older callback can arrive while a newer sign-in is still in progress.
      if (landing && current && item.attempt !== attempt) return;
      win.sessionStorage.removeItem(this.storageKey);
      if (!landing || !current || item.version !== 2 || typeof item.evidence !== 'string' ||
          !item.evidence || typeof item.path !== 'string') return;
      const path = this.parse(item.path)?.toString();
      if (!path || path !== item.path || win.location.hash ||
          win.location.search !== '?organizerReturn=' + attempt) return;
      const target: 'list' | 'audit' | 'create' | 'questions' | 'details' = path === '/audit-logs' ? 'audit' : path === '/ref-tests' ? 'list' :
        path === '/ref-tests/create' ? 'create' : path.endsWith('/questions') ? 'questions' : 'details';
      const generation = ++this.generation;
      const callbackUrl = win.location.href;
      return {
        path, target, evidence: item.evidence as string,
        current: () => this.generation === generation && win.location.href === callbackUrl && item.expires > Date.now(),
      };
    } catch {
      this.cancelReturn(win);
    }
    return;
  }

  cancelReturn(win: Window): void {
    this.generation++;
    try { win.sessionStorage.removeItem(this.storageKey); } catch { /* No storage. */ }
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
