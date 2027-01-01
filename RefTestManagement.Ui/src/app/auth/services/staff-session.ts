import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { computed, DestroyRef, DOCUMENT, inject, Service, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { firstValueFrom, forkJoin, fromEvent, merge, of, switchMap, takeUntil, timeout } from 'rxjs';
import { User } from '../models/user';

const interval = 60_000;
const bypass = { 'Cache-Control': 'no-store', 'ngsw-bypass': 'true' };
type Phase = 'checking' | 'ready' | 'unavailable' | 'anonymous' | 'retired';
interface Viewer { readonly user: User; readonly grants: string[] }
interface Proof { readonly version: number; readonly marker: string }

function valid(proof: Proof): boolean {
  return proof?.version === 1 && typeof proof.marker === 'string' &&
    /^[A-F0-9]{64}$/.test(proof.marker) && Object.keys(proof).length === 2;
}

function register<T>(listeners: Set<T>, callback: T) {
  listeners.add(callback);
  return () => { listeners.delete(callback); };
}

/**
 * One browser document owns at most one authenticated sign-in. Recoverable checks
 * retain the mounted viewer, but private interactions require a ready session.
 * The comparison marker never leaves memory except in same-origin API headers.
 */
@Service()
export class StaffSession {
  private readonly http = inject(HttpClient);
  private readonly doc = inject(DOCUMENT);
  private readonly destroy = inject(DestroyRef);
  private readonly state = signal<Phase>('checking');
  private readonly snapshot = signal<Viewer | null>(null);
  readonly phase = this.state.asReadonly();
  readonly viewer = this.snapshot.asReadonly();
  readonly locked = computed(() => this.phase() !== 'ready');
  readonly notice = signal<'notSent' | 'uncertain' | null>(null);
  private readonly ready = new Set<() => void>();
  private readonly suspension = new Set<() => void>();
  private readonly retirement = new Set<() => void>();
  private readonly verification = new Set<() => Promise<void>>();
  private readonly shielding = new Set<(locked: boolean) => void>();
  private marker?: string;
  private channel?: BroadcastChannel;
  private timer?: ReturnType<typeof setTimeout>;
  private check?: AbortController;
  private returning?: AbortController;
  private requests = new AbortController();
  private due = 0;
  private hidden = false;
  private offline = false;
  private announced = false;

  /** Abort handles are replaced on suspension, never rebound to existing work. */
  get lifetime(): AbortSignal { return this.requests.signal; }
  onReady(callback: () => void) { return register(this.ready, callback); }
  onSuspend(callback: () => void) { return register(this.suspension, callback); }
  onRetire(callback: () => void) { return register(this.retirement, callback); }
  onVerified(callback: () => Promise<void>) { return register(this.verification, callback); }
  onShield(callback: (locked: boolean) => void) { return register(this.shielding, callback); }

  constructor() {
    const win = this.doc.defaultView;
    if (!win) return;
    // A user returning to the neutral landing has not signed in again. No
    // sibling should abandon its own request just because recovery finished.
    if (win.location.pathname === '/' && win.location.search === '?staff-return' && !win.location.hash) {
      this.announced = true;
      win.history.replaceState(win.history.state, '', '/');
    }
    this.hidden = this.doc.visibilityState === 'hidden';
    this.offline = win.navigator.onLine === false;
    try {
      this.channel = new BroadcastChannel('rtm-staff');
      this.channel.onmessage = event => {
        if (event.data === 'recheck') this.resume(true);
      };
    } catch { /* The timer, return and write checks are independent of this hint. */ }

    // A window can lose focus without ever becoming hidden. A later focus
    // must not share the outstanding check from the previous visit.
    fromEvent(win, 'blur').pipe(takeUntilDestroyed()).subscribe(() => {
      this.returning = undefined;
    });
    fromEvent(win, 'pagehide').pipe(takeUntilDestroyed()).subscribe(() => {
      this.hidden = true;
      this.suspend();
    });
    fromEvent(win, 'offline').pipe(takeUntilDestroyed()).subscribe(() => {
      this.offline = true;
      this.suspend();
    });
    merge(fromEvent(win, 'pageshow'), fromEvent(win, 'focus'), fromEvent(win, 'online'),
      fromEvent(this.doc, 'visibilitychange')).pipe(takeUntilDestroyed()).subscribe(event => {
      if (event.type === 'online') this.offline = false;
      this.hidden = this.doc.visibilityState === 'hidden';
      this.resume();
    });
    this.destroy.onDestroy(() => {
      this.channel?.close();
      clearTimeout(this.timer);
      this.check?.abort();
      this.requests.abort();
      this.ready.clear();
      this.suspension.clear();
      this.retirement.clear();
      this.shielding.clear();
      this.verification.clear();
    });
    if (this.hidden || this.offline) this.suspend();
    else void this.verify();
  }

  headers(): Record<string, string> {
    return this.marker ? { ...bypass, 'X-RTM-Staff-Session': this.marker } : { ...bypass };
  }

  private notify(): void {
    try { this.channel?.postMessage('recheck'); } catch { /* Fallback checks stay active. */ }
  }

  private change(phase: Phase): void {
    this.state.set(phase);
    for (const shield of this.shielding) shield(phase !== 'ready');
  }

  private cancelWork(): void {
    for (const stop of this.suspension) stop();
    this.requests.abort();
  }

  private suspend(): void {
    if (this.phase() === 'retired') return;
    clearTimeout(this.timer);
    this.change(this.offline ? 'unavailable' : 'checking');
    this.check?.abort();
    this.cancelWork();
    this.requests = new AbortController();
  }

  private resume(hint = false): void {
    if (this.phase() === 'retired') return;
    // Focus, pageshow and visibility can describe the same return. A new hint
    // always supersedes the older probe, even while that return is in flight.
    if (!hint && !this.hidden && !this.offline && this.check &&
        !this.check.signal.aborted && this.returning === this.check) return;
    this.suspend();
    if (!this.hidden && !this.offline) {
      void this.verify();
      this.returning = this.check;
    }
  }

  private retire(): void {
    if (this.phase() === 'retired') return;
    this.change('retired');
    this.notice.set(null);
    this.marker = undefined;
    this.snapshot.set(null);
    clearTimeout(this.timer);
    this.check?.abort();
    this.cancelWork();
    for (const dispose of this.retirement) dispose();
    this.notify();
  }

  /** Permit a terminal response to invalidate only its own still-current request. */
  refused(error: unknown): void {
    if (error && typeof error === 'object') {
      const status = 'status' in error ? error.status : 'statusCode' in error ? error.statusCode : null;
      if (status === 401 || status === 409) this.retire();
    }
  }

  private schedule(): void {
    clearTimeout(this.timer);
    if (this.hidden || this.offline || this.phase() === 'retired' || this.destroy.destroyed) return;
    this.timer = setTimeout(() => void this.verify(), Math.max(0, this.due - Date.now()));
  }

  /** A delayed foreground timer cannot extend a verified view indefinitely. */
  fresh(): boolean {
    if (this.locked()) return false;
    if (Date.now() < this.due) return true;
    this.resume();
    return false;
  }

  /** Never authorize a write with an earlier poll or another action's preflight. */
  async beforeWrite(): Promise<boolean> {
    const owner = this.viewer();
    const lifetime = this.lifetime;
    return !!owner && this.fresh() && await this.verify() && !lifetime.aborted &&
      this.viewer()?.grants === owner.grants && this.fresh();
  }

  async verify(): Promise<boolean> {
    if (this.phase() === 'retired' || this.hidden || this.offline || this.destroy.destroyed) return false;
    const current = new AbortController();
    this.check?.abort();
    this.check = current;
    this.due = Date.now() + interval;
    clearTimeout(this.timer);
    this.change('checking');
    try {
      const result = await firstValueFrom(
        this.http.get<Proof>('/Account/Session', { headers: bypass }).pipe(
          switchMap(proof => {
            if (!valid(proof)) throw new Error('Unverified staff session');
            if (this.marker && proof.marker !== this.marker) return of(null);
            const headers = { ...bypass, 'X-RTM-Staff-Session': proof.marker };
            return forkJoin({
              proof: of(proof),
              user: this.http.get<User>('/Account/User', { headers }),
              grants: this.http.get<string[]>('/Account/Permissions', { headers }),
            });
          }),
          timeout(10_000),
          takeUntil(fromEvent(current.signal, 'abort')),
        ),
      );
      if (current.signal.aborted) return false;
      if (!result) {
        this.retire();
        return false;
      }
      const { user, grants, proof } = result;
      if (!user || typeof user.sub !== 'string' || !user.sub.trim() ||
          typeof user.name !== 'string' || !Array.isArray(grants) ||
          grants.some(grant => typeof grant !== 'string' || !grant.trim())) {
        throw new Error('Unverified staff profile');
      }
      const previous = this.viewer();
      if (previous && user.sub !== previous.user.sub) {
        this.retire();
        return false;
      }
      this.marker = proof.marker;
      // Preserve the original grant reference when only the cookie was renewed.
      const unchanged = previous?.grants.length === grants.length &&
        previous.grants.every((grant, index) => grant === grants[index]);
      if (previous && !unchanged) {
        this.cancelWork();
        this.requests = new AbortController();
      }
      if (!unchanged || previous.user.name !== user.name || previous.user.email !== user.email ||
          previous.user.picture !== user.picture) {
        this.snapshot.set({ user, grants: unchanged ? previous.grants : grants });
      }
      await Promise.all([...this.verification].map(refresh => refresh()));
      if (current.signal.aborted) return false;
      this.change('ready');
      for (const start of this.ready) start();
      if (!this.announced) {
        this.announced = true;
        this.notify();
      }
      return true;
    } catch (error) {
      if (current.signal.aborted) return false;
      if (error instanceof HttpErrorResponse && error.status === 401 && !this.marker) {
        this.change('anonymous');
      } else {
        this.refused(error);
        if (!current.signal.aborted) {
          this.suspend();
          this.change('unavailable');
        }
      }
      return false;
    } finally {
      if (this.check === current) {
        this.check = undefined;
        this.schedule();
      }
    }
  }

  /** Clear local work before contacting the server, including during a provider outage. */
  async logout(): Promise<string | null> {
    if (!this.marker) return null;
    const headers = this.headers();
    this.retire();
    try {
      const reply = await firstValueFrom(this.http.post<{ destination: string }>(
        '/Account/Logout', null, { headers, timeout: 10_000 },
      ));
      this.notify();
      const url = new URL(reply.destination);
      return url.protocol === 'https:' || (url.protocol === 'http:' && url.hostname === 'localhost')
        ? url.href : null;
    } catch {
      return null;
    }
  }
}
