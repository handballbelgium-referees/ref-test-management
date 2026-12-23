import { afterNextRender, afterRenderEffect, Component, computed, DestroyRef, effect, ElementRef, inject, viewChild } from '@angular/core';
import { Router } from '@angular/router';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { HasPermission } from '../auth/directives/has-permission.directive';
import { Permissions } from '../auth/models/permissions';
import { RecoveryDestination } from '../auth/services/recovery-destination';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { LANGUAGE_NAMES } from '../services/language-config';
import { Banner } from '../shared/components/banner/banner';

@Component({
  selector: 'app-home',
  imports: [TranslatePipe, Banner, HasPermission],
  templateUrl: './home.html',
  host: {
    class: 'block',
  },
})
export class Home {
  private readonly _auth = inject(Auth);
  private readonly _translate = inject(TranslateService);
  private readonly _permissions = inject(PermissionsService);

  protected readonly Permissions = Permissions;

  protected readonly hasQuickActions = computed(
    () =>
      this._permissions.hasPermission(Permissions.RefTests.Create) ||
      this._permissions.hasPermission(Permissions.RefTests.ViewList) ||
      this._permissions.hasPermission(Permissions.AuditLogs.View),
  );

  protected readonly languageCount = computed(() => this._translate.getLangs().length);
  protected readonly languageList = computed(() =>
    this._translate
      .getLangs()
      .map((lang) => LANGUAGE_NAMES[lang as keyof typeof LANGUAGE_NAMES])
      .join(', '),
  );

  protected readonly isLoggedIn = computed(
    () => this._auth.authenticationState().status === 'authenticated',
  );

  protected readonly hasAuthenticationCheckError = computed(
    () => this._auth.authenticationState().status === 'error',
  );

  protected readonly isLoading = computed(() => {
    const authenticationState = this._auth.authenticationState();
    if (authenticationState.status === 'checking') return true;
    if (
      authenticationState.status === 'authenticated' &&
      this._permissions.permissions() === undefined
    ) {
      return true;
    }
    return false;
  });

  protected readonly recovery = inject(RecoveryDestination);
  protected readonly denied = computed(() =>
    this._auth.authenticationState().status === 'denied' || this.recovery.accessDenied());
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');
  private readonly retryButton = viewChild<ElementRef<HTMLButtonElement>>('retryButton');

  constructor() {
    const previous = inject(Router).currentNavigation()?.previousNavigation?.finalUrl?.toString();
    if (previous && this.recovery.parse(previous)) {
      afterNextRender(() => {
        const heading = this.heading()?.nativeElement;
        if (heading && !this.retryButton() && heading.ownerDocument.activeElement === heading.ownerDocument.body) {
          heading.focus();
        }
      });
    }
    afterRenderEffect(() => {
      const retry = this.retryButton()?.nativeElement;
      if (retry && retry.ownerDocument.activeElement === retry.ownerDocument.body) retry.focus();
    });
    inject(DestroyRef).onDestroy(() => this.recovery.clear());
    effect(() => {
      if (this.isLoggedIn() && this.recovery.destination()) this.recovery.resume();
    });
  }

  protected retryAuthenticationCheck(): void {
    this._auth.retryAuthenticationCheck();
  }

  protected cancelRecovery(): void {
    this._auth.cancelRecovery();
  }

  protected login(): void {
    this._auth.login();
  }
}
