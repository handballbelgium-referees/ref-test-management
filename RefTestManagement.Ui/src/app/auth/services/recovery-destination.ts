import { inject, Service, signal } from '@angular/core';
import { Router, UrlTree } from '@angular/router';
import { refTestRouteId } from '../../ref-tests/ref-test-route-id';

export type OrganizerReturnProofs = { reference: string; cancellation: string };

type StoredReturn = OrganizerReturnProofs & {
  version: 3;
  attempt: string;
  path: string;
  expires: number;
};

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
    if (['/audit-logs', '/ref-tests', '/ref-tests/create'].includes(path)) return this.router.parseUrl(path);
    const match = /^\/ref-tests\/([^/]+)(\/(?:details|questions))?$/.exec(path);
    if (!match) return null;
    const id = refTestRouteId(match[1]);
    return id ? this.router.parseUrl('/ref-tests/' + id + (match[2] ?? '')) : null;
  }

  private readonly storageKey = 'organizer-return';
  private readonly cancelling = new Set<string>();
  private active?: { proof: StoredReturn; callbackUrl: string; tab: Window };

  /** No account data or draft is persisted. Keep the route and its proofs in this tab. */
  prepareReturn(win: Window, url: string, proofs?: OrganizerReturnProofs): string {
    this.cancelReturn(win);
    const path = this.parse(url)?.toString();
    if (!proofs?.reference || !proofs.cancellation || !path) return '/';
    try {
      const attempt = win.crypto.randomUUID();
      win.sessionStorage.setItem(this.storageKey, JSON.stringify({
        version: 3, attempt, path, ...proofs, expires: Date.now() + 600_000,
      }));
      return '/?organizerReturn=' + attempt;
    } catch {
      return '/';
    }
  }

  private stored(win: Window): StoredReturn | undefined {
    try {
      const raw = win.sessionStorage.getItem(this.storageKey);
      if (!raw) return;
      const item: Partial<StoredReturn> | null = JSON.parse(raw);
      if (item?.version === 3 && typeof item.attempt === 'string' && typeof item.path === 'string' &&
          typeof item.reference === 'string' && !!item.reference && item.reference.length <= 4096 &&
          typeof item.cancellation === 'string' && !!item.cancellation && item.cancellation.length <= 4096 &&
          typeof item.expires === 'number' && Number.isFinite(item.expires) && item.expires > Date.now()) {
        return item as StoredReturn;
      }
    } catch { /* Missing or unusable storage cannot authorize navigation. */ }
    return;
  }

  private clearStored(win: Window): void {
    try { win.sessionStorage.removeItem(this.storageKey); } catch { /* No storage. */ }
  }

  takeReturn(win: Window | null) {
    if (!win) return;
    const item = this.stored(win);
    const attempt = new URLSearchParams(win.location.search).get('organizerReturn');
    const landing = win.location.pathname === '/' && !!attempt;
    // Leave newer pending sign-in state alone when an older callback arrives.
    if (landing && item && item.attempt !== attempt) return;
    this.clearStored(win);
    if (!item) return;
    const path = this.parse(item.path)?.toString();
    if (!landing || !path || path !== item.path || win.location.hash ||
        win.location.search !== '?organizerReturn=' + attempt) {
      this.cancelProof(win, item);
      return;
    }
    const target: 'list' | 'audit' | 'create' | 'questions' | 'details' = path === '/audit-logs' ? 'audit' : path === '/ref-tests' ? 'list' :
      path === '/ref-tests/create' ? 'create' : path.endsWith('/questions') ? 'questions' : 'details';
    const taken = { proof: item, callbackUrl: win.location.href, tab: win };
    this.active = taken;
    return {
      path, target, evidence: item.reference,
      current: () => this.active === taken && win.location.href === taken.callbackUrl && item.expires > Date.now(),
      finish: () => { if (this.active === taken) this.active = undefined; },
      cancel: () => { if (this.active === taken) this.cancelActiveReturn(); },
    };
  }

  cancelObsoleteReturn(win: Window | null, route: string): void {
    if (!this.active || !win) return;
    if (this.active.callbackUrl !== win.location.href ||
        route !== win.location.pathname + win.location.search + win.location.hash) this.cancelActiveReturn();
  }

  cancelReturn(win: Window | null): void {
    if (win) {
      const pending = this.stored(win);
      this.clearStored(win);
      if (pending) this.cancelProof(win, pending);
    }
    this.cancelActiveReturn();
  }

  cancelActiveReturn(): void {
    const active = this.active;
    this.active = undefined;
    if (active) this.cancelProof(active.tab, active.proof);
  }

  private cancelProof(win: Window, ticket: StoredReturn): void {
    const proof = ticket.cancellation;
    if (ticket.expires <= Date.now() || this.cancelling.has(proof)) return;
    this.cancelling.add(proof);
    // This request can outlive a sign-out navigation. The app's XHR transport
    // cannot keep its requests alive when the document unloads.
    void win.fetch('/Account/CancelReturn', {
      method: 'POST',
      headers: { 'X-Organizer-Return-Protocol': '3', 'X-Organizer-Cancellation': proof },
      mode: 'same-origin',
      credentials: 'same-origin',
      redirect: 'error',
      keepalive: true,
      signal: AbortSignal.timeout(3000),
    }).catch(() => {
      // The local return is already gone. Unknown delivery cannot authorize navigation.
    }).finally(() => this.cancelling.delete(proof));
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
