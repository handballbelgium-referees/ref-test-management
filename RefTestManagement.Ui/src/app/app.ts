import {
  afterEveryRender,
  Component,
  Injector,
  computed,
  DestroyRef,
  ElementRef,
  effect,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import { Title } from '@angular/platform-browser';
import { ActivatedRoute, NavigationEnd, Router, RouterOutlet } from '@angular/router';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { filter, map } from 'rxjs';
import { APP_VERSION } from '../version';
import type { StaffAccess } from './app.routes';
import { PermissionsService } from './auth/services/permissions';
import type { FeatureCapabilities } from './services/feature-capabilities';
import { Banner as BannerService } from './services/banner';
import { Banner } from './shared/components/banner/banner';
import { Auth } from './auth/services/auth';
import { CookieBanner } from './cookie-banner/cookie-banner';
import { Language, LanguageConfig } from './services/language-config';
import { PwaUpdate } from './services/pwa-update';
import { brusselsToday } from './shared/utils/brussels-time';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet, TranslatePipe, CookieBanner, Banner],
  templateUrl: './app.html',
  host: {
    class: 'block',
    '(document:click)': 'onDocumentClick()',
    '(document:keydown.escape)': 'onEscape()',
  },
})
export class App {
  private readonly _translate = inject(TranslateService);
  private readonly _auth = inject(Auth);
  private readonly _titleService = inject(Title);
  private readonly _route = inject(ActivatedRoute);
  private readonly _router = inject(Router);
  private readonly _destroyRef = inject(DestroyRef);
  private readonly _languageConfigService = inject(LanguageConfig);
  private readonly _pwaUpdateService = inject(PwaUpdate);

  private readonly _isRefTestRoute = toSignal(
    this._router.events.pipe(
      filter((event) => event instanceof NavigationEnd),
      map(() => this._router.url.startsWith('/ref-test/')),
      takeUntilDestroyed(this._destroyRef),
    ),
    { initialValue: this._router.url.startsWith('/ref-test/') },
  );

  protected readonly isLoggedIn = computed(() => !!this._auth.isAuthenticated());
  protected readonly user = this._auth.user;
  protected readonly showAuthUI = computed(() => !this._isRefTestRoute());

  protected readonly showLanguageMenu = signal(false);
  private readonly _languageToggle = viewChild<ElementRef<HTMLButtonElement>>('languageToggle');
  protected readonly version = APP_VERSION;
  protected readonly currentYear = computed(() => brusselsToday().getFullYear());
  protected readonly availableLanguages = toSignal(
    this._languageConfigService.getAvailableLanguages(),
    { initialValue: [] },
  );

  private readonly session = this._auth.session;
  private readonly root = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
  private readonly injector = inject(Injector);
  private readonly banners = inject(BannerService);
  protected readonly feedback = this.banners.createIsolated();
  private readonly paths = signal<StaffAccess[]>([]);
  private readonly featureService = signal<FeatureCapabilities | null>(null);
  private readonly publicFlow = signal(false);
  private previousFocus?: HTMLElement;
  private readonly dialogs = new Set<HTMLDialogElement>();
  private readonly delayElapsed = signal(false);
  protected readonly phase = this.session.phase;
  protected readonly protectedRoute = computed(() => this.paths().length > 0);
  protected readonly ended = computed(() => this.phase() === 'retired');
  protected readonly denied = computed(() => {
    if (!this.protectedRoute() || this.phase() !== 'ready') return false;
    const permissions = this.injector.get(PermissionsService);
    const features = this.featureService();
    return this.paths().some(rule =>
      rule.permissions.some(grant => !permissions.hasPermission(grant)) ||
      (rule.feature && features?.status() === 'ready' && !features.has(rule.feature)));
  });
  private readonly accessPending = computed(() =>
    this.paths().some(rule => rule.feature) && this.featureService()?.status() !== 'ready',
  );
  protected readonly concealed = computed(() =>
    this.protectedRoute() && (this.session.locked() || this.denied() || this.accessPending()),
  );
  protected readonly feedbackKey = computed(() => {
    if (this.publicFlow()) return null;
    if (this.ended()) return this._auth.signingOut() ? 'signingOut'
      : this._auth.logoutFailed() ? 'logoutFailed' : 'ended';
    if (this.phase() === 'unavailable' && (this.protectedRoute() || this.session.viewer())) return 'unavailable';
    if (this.phase() === 'ready' && this.accessPending() && this.featureService()?.status() === 'unavailable') {
      return 'accessUnavailable';
    }
    if (this.concealed()) return this.delayElapsed() ? 'checking' : null;
    return this.session.notice();
  });

  private trackRoute(): void {
    // Use the committed route. A cancelled navigation must leave the participant
    // exam mounted and must not expose a previously hidden staff component.
    const rules: StaffAccess[] = [];
    let snapshot = this._router.routerState.snapshot.root.firstChild;
    while (snapshot) {
      const rule: StaffAccess | undefined = snapshot.routeConfig?.data?.['staffAccess'];
      if (rule) rules.push(rule);
      snapshot = snapshot.firstChild;
    }
    this.publicFlow.set(/^\/(?:ref-test|privacy|cookies)(?:[/?#;]|$)/.test(this._router.url));
    this.paths.set(rules);
    if (rules.some(rule => rule.feature) && !this.featureService()) {
      void import('./services/feature-capabilities').then(({ FeatureCapabilities }) => {
        if (!this._destroyRef.destroyed) this.featureService.set(this.injector.get(FeatureCapabilities));
      });
    }
  }

  private protectStaffView(): void {
    this.trackRoute();
    this._router.events.pipe(filter(event => event instanceof NavigationEnd), takeUntilDestroyed())
      .subscribe(() => this.trackRoute());

    // pagehide may freeze the document before zoneless rendering runs. Hide the
    // existing nodes synchronously. Only restore after an authorized render.
    this._destroyRef.onDestroy(this.session.onShield(locked => {
      if (locked) this.conceal();
    }));
    this._destroyRef.onDestroy(this.session.onRetire(() => {
      this.previousFocus = undefined;
      this.dialogs.clear();
      this.banners.clear();
    }));

    const blockStaleInput = (event: Event) => {
      if (!(event.target instanceof Element) || !event.target.closest('[data-staff-private]')) return;
      if (!this.session.fresh() || this.concealed()) {
        event.preventDefault();
        event.stopImmediatePropagation();
      }
    };
    for (const type of ['pointerdown', 'keydown', 'click', 'beforeinput', 'submit', 'copy']) {
      this.root.addEventListener(type, blockStaleInput, true);
      this._destroyRef.onDestroy(() => this.root.removeEventListener(type, blockStaleInput, true));
    }

    effect(() => {
      if (this.denied() || (this.ended() && this.protectedRoute())) {
        this.previousFocus = undefined;
        this.dialogs.clear();
        void this._router.navigateByUrl('/', { replaceUrl: true });
      }
    });
    effect(onCleanup => {
      this.delayElapsed.set(false);
      if (this.concealed()) {
        const handle = setTimeout(() => this.delayElapsed.set(true), 500);
        onCleanup(() => clearTimeout(handle));
      }
    });
    effect(() => {
      this._translate.currentLang();
      const key = this.feedbackKey();
      const warning = key === 'uncertain' || key === 'logoutFailed' || key === 'unavailable';
      this.feedback.status(key ? this._translate.instant('staffSession.' + key) : null, warning);
    });
    afterEveryRender(() => {
      const locked = this.session.locked() || this.concealed();
      if (locked) this.conceal();
      for (const element of this.root.querySelectorAll<HTMLElement>('[data-staff-shielded]')) {
        if (locked && element.hasAttribute('data-staff-private')) continue;
        element.hidden = false;
        element.inert = false;
        element.removeAttribute('data-staff-shielded');
      }
      if (locked) return;
      for (const dialog of this.dialogs) {
        if (dialog.isConnected && !dialog.open && dialog.closest('[data-staff-private]')) {
          dialog.showModal();
        }
      }
      this.dialogs.clear();
      const focus = this.previousFocus;
      this.previousFocus = undefined;
      if (focus?.isConnected && focus.closest('[data-staff-private]')) focus.focus({ preventScroll: true });
    });
  }

  private conceal(): void {
    const active = this.root.ownerDocument.activeElement;
    if (active instanceof HTMLElement && active.closest('[data-staff-private]')) this.previousFocus ??= active;
    // A native modal escapes its ancestor's inert state. Release its top-layer
    // focus trap without cancelling the editor so Retry remains reachable.
    for (const dialog of this.root.querySelectorAll<HTMLDialogElement>('[data-staff-private] dialog[open]')) {
      this.dialogs.add(dialog);
      dialog.close();
    }
    for (const element of this.root.querySelectorAll<HTMLElement>('[data-staff-private]')) {
      element.setAttribute('data-staff-shielded', '');
      element.inert = true;
      element.hidden = true;
    }
  }

  protected dismissNotice(): void {
    this.session.notice.set(null);
  }

  protected retry(): void {
    this._auth.retryAuthenticationCheck();
  }

  protected continueAtHome(): void {
    window.location.replace('/?staff-return');
  }

  constructor() {
    this.protectStaffView();
    // Older invitations remain usable when their language has since been disabled.
    this._route.queryParams.pipe(takeUntilDestroyed(this._destroyRef)).subscribe((params) => {
      const requested = this.availableLanguages().find(language => language.code === params['lang']);
      if (requested) this.useLanguage(requested.code);
    });

    // Update page title when language changes
    this._translate.onLangChange.pipe(takeUntilDestroyed(this._destroyRef)).subscribe(() => {
      this.updateTitle();
    });

    // Set initial title
    this.updateTitle();

    // Update title when route changes
    effect(() => {
      this._isRefTestRoute();
      this.updateTitle();
    });

    // Initialize PWA update checking with proper subscription cleanup
    this._pwaUpdateService.initializeUpdateCheck(this._destroyRef);
  }

  private updateTitle(): void {
    const titleKey = this._isRefTestRoute() ? 'ref_test.page_title' : 'app.page_title';
    this._translate
      .get(titleKey)
      .pipe(takeUntilDestroyed(this._destroyRef))
      .subscribe((title: string) => {
        this._titleService.setTitle(title);
      });
  }

  protected get currentLocale(): Language {
    const currentLanguage = this._translate.getCurrentLang();
    return this.availableLanguages().find(language => language.code === currentLanguage)?.code
      ?? this._languageConfigService.initialLanguage;
  }

  protected setLanguage(lang: Language): void {
    if (!this.availableLanguages().some(language => language.code === lang)) return;
    this.useLanguage(lang);
    this.showLanguageMenu.set(false);
    this._languageToggle()?.nativeElement.focus();
  }

  private useLanguage(lang: Language): void {
    if (lang !== this._translate.getCurrentLang()) this._translate.use(lang);
    localStorage.setItem('app-language', lang);
  }

  protected toggleLanguageMenu(event: Event): void {
    event.stopPropagation();
    this.showLanguageMenu.update((v) => !v);
  }

  protected onDocumentClick(): void {
    if (this.showLanguageMenu()) {
      this.showLanguageMenu.set(false);
    }
  }

  protected onEscape(): void {
    if (!this.showLanguageMenu()) return;
    this.showLanguageMenu.set(false);
    this._languageToggle()?.nativeElement.focus();
  }

  protected login(): void {
    this._auth.login();
  }

  protected logout(): void {
    void this._auth.logout();
  }

  protected getInitials(name: string): string {
    return name
      .split(' ')
      .map((part) => part[0])
      .join('')
      .toUpperCase()
      .slice(0, 2);
  }
}
