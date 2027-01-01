import { computed, inject, Service, signal } from '@angular/core';
import { toObservable } from '@angular/core/rxjs-interop';
import { filter, map } from 'rxjs';
import { StaffSession } from './staff-session';

type AuthenticationState =
  | { status: 'checking' }
  | { status: 'authenticated' }
  | { status: 'unauthenticated' }
  | { status: 'error' };

@Service()
export class Auth {
  readonly session = inject(StaffSession);
  readonly logoutFailed = signal(false);
  readonly signingOut = signal(false);

  private readonly access = computed<AuthenticationState>(() => {
    switch (this.session.phase()) {
      case 'ready': return { status: 'authenticated' };
      case 'unavailable': return { status: 'error' };
      case 'checking': return { status: 'checking' };
      default: return { status: 'unauthenticated' };
    }
  });

  // Guards wait for verified access. Mounted forms keep their last viewer while
  // hidden, so a transient check never looks like a logout to draft cleanup.
  readonly authenticationState$ = toObservable(this.access);
  readonly authenticationState = computed<AuthenticationState>(() =>
    this.session.viewer() ? { status: 'authenticated' } : this.access());
  readonly isAuthenticated$ = this.authenticationState$.pipe(
    filter(state => state.status === 'authenticated' || state.status === 'unauthenticated'),
    map(state => state.status === 'authenticated'),
  );
  readonly isAuthenticated = computed(() => {
    const status = this.authenticationState().status;
    return status === 'authenticated' ? true : status === 'unauthenticated' ? false : undefined;
  });
  readonly user = computed(() => this.session.viewer()?.user ?? (this.isAuthenticated() === false ? null : undefined));

  /** Recheck a failed identity check without reloading an authorized draft. */
  retryAuthenticationCheck(): void {
    void this.session.verify();
  }

  login(): void {
    // Never pass a private route, record ID or participant fragment to the provider.
    const returnUrl = window.location.origin + '/';
    window.location.href = '/Account/Login?returnUrl=' + encodeURIComponent(returnUrl);
  }

  async logout(): Promise<void> {
    this.signingOut.set(true);
    const destination = await this.session.logout();
    if (destination) {
      window.location.replace(destination);
    } else {
      this.logoutFailed.set(true);
      this.signingOut.set(false);
    }
  }
}
