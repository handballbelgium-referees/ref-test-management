import { Component, computed, inject } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import { TranslatePipe } from '@ngx-translate/core';
import { HasPermission } from '../auth/directives/has-permission.directive';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';
import { LanguageConfig } from '../services/language-config';
import { Banner } from '../shared/components/banner/banner';

@Component({
  selector: 'app-home',
  imports: [TranslatePipe, Banner, HasPermission, RouterLink],
  templateUrl: './home.html',
  host: {
    class: 'block',
  },
})
export class Home {
  private readonly _auth = inject(Auth);
  private readonly _languages = toSignal(inject(LanguageConfig).getAvailableLanguages(), {
    initialValue: [],
  });
  private readonly _permissions = inject(PermissionsService);
  private readonly _features = inject(FeatureCapabilities);

  protected readonly retired = computed(() => this._auth.session?.phase() === 'retired');
  protected readonly Permissions = Permissions;
  protected readonly canBrowseSessions = computed(() =>
    ExamSessionAccess.directory.every((grant) => this._permissions.hasPermission(grant)),
  );
  protected readonly canCreateSession = computed(
    () => this._features.has('CreateSessions') &&
      ExamSessionAccess.create.every((grant) => this._permissions.hasPermission(grant)),
  );
  protected readonly canCreateStandalone = computed(
    () => this._features.has('CreateStandalone') &&
      this._permissions.hasPermission(Permissions.RefTests.Create),
  );

  protected readonly canManageGroups = computed(
    () => this._features.has('ManageParticipantGroups') &&
      this._permissions.hasPermission(Permissions.ParticipantGroups.View) &&
      this._permissions.hasPermission(Permissions.ParticipantGroups.Edit),
  );

  protected readonly canBrowseAudit = computed(
    () => this._features.has('AuditBrowser') && this._permissions.hasPermission(Permissions.AuditLogs.View),
  );
  protected readonly canReviewMailbox = computed(() =>
    this._permissions.hasPermission(Permissions.Privacy.ReviewMailbox),
  );
  protected readonly hasQuickActions = computed(
    () =>
      this.canCreateStandalone() ||
      this.canCreateSession() ||
      this._permissions.hasPermission(Permissions.RefTests.ViewList) ||
      this.canManageGroups() ||
      this.canBrowseAudit() ||
      this.canReviewMailbox() ||
      this._permissions.hasPermission(Permissions.Settings.View),
  );

  protected readonly languageCount = computed(() => this._languages().length);
  protected readonly languageList = computed(() =>
    this._languages().map(language => language.name).join(', '),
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

  protected retryAuthenticationCheck(): void {
    this._auth.retryAuthenticationCheck();
  }

  protected login(): void {
    this._auth.login();
  }
}
