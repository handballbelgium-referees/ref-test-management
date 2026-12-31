import {
  Component,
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
import { Auth } from './auth/services/auth';
import { CookieBanner } from './cookie-banner/cookie-banner';
import { Language, LanguageConfig } from './services/language-config';
import { PwaUpdate } from './services/pwa-update';
import { brusselsToday } from './shared/utils/brussels-time';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet, TranslatePipe, CookieBanner],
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

  constructor() {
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
    this._auth.logout();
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
