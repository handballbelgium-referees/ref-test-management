import { CatalogLoader } from './catalog-loader';
import { DOCUMENT } from '@angular/common';
import { DestroyRef, Service, inject } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { TranslateService } from '@ngx-translate/core';
import { Observable, defer, first, map, retry, shareReplay, switchMap, throwError, timeout, timer } from 'rxjs';
import { GetEnabledLanguagesGQL } from '../../../graphql/generated';

export type Language = 'en' | 'nl' | 'fr' | 'de';

export interface ILanguageInfo {
  code: Language;
  name: string;
}

// Retry only this startup read. Apollo's general retry link skips it so the budgets cannot multiply.
function retryDelay(error: unknown, attempt: number) {
  const failure = error as { status?: number; statusCode?: number; errors?: { extensions?: { code?: string } }[] };
  const status = failure?.status ?? failure?.statusCode;
  if ((status !== undefined && ![0, 200, 502, 503, 504].includes(status)) ||
      failure?.errors?.some(e => ['UNAUTHENTICATED', 'FORBIDDEN', 'AUTH_NOT_AUTHORIZED', 'GRAPHQL_VALIDATION_FAILED']
        .includes(e.extensions?.code ?? ''))) {
    return throwError(() => error);
  }
  return timer(1000 * 2 ** (attempt - 1) + Math.floor(Math.random() * 250));
}

export const LANGUAGE_NAMES: Record<Language, string> = {
  en: 'English',
  nl: 'Nederlands',
  fr: 'Français',
  de: 'Deutsch',
};

@Service()
export class LanguageConfig {
  private readonly _document = inject(DOCUMENT);
  private readonly _destroyRef = inject(DestroyRef);
  private readonly _getEnabledLanguagesGQL = inject(GetEnabledLanguagesGQL);
  private readonly catalogs = inject(CatalogLoader);
  private readonly _translate = inject(TranslateService);
  private _availableLanguages$: Observable<ILanguageInfo[]> | undefined;
  private _initialLanguage: Language | undefined;

  constructor() {
    this._translate.onLangChange
      .pipe(takeUntilDestroyed(this._destroyRef))
      .subscribe(({ lang }) => {
        if (this._translate.getLangs().includes(lang)) {
          this._document.documentElement.lang = lang;
        }
      });
  }

  get initialLanguage(): Language {
    if (!this._initialLanguage) {
      throw new Error('The initial language has not been resolved.');
    }
    return this._initialLanguage;
  }

  getAvailableLanguages(): Observable<ILanguageInfo[]> {
    if (!this._availableLanguages$) {
      this._availableLanguages$ = defer(() => this._getEnabledLanguagesGQL.fetch({
        fetchPolicy: 'no-cache', context: { queryDeduplication: false },
      })).pipe(
        timeout(5000),
        first(),
        map((result) => {
          if (result.error) throw result.error;
          const codes = result.data?.enabledLanguages;
          if (!Array.isArray(codes) || !codes.length || new Set(codes).size !== codes.length ||
              !codes.every((code): code is Language => this.isValidLanguage(code))) {
            throw new Error('Invalid language configuration.');
          }
          return codes.map(code => ({ code, name: LANGUAGE_NAMES[code] }));
        }),
        retry({ count: 3, delay: retryDelay }),
        timeout(30_000),
        shareReplay(1),
      );
    }
    return this._availableLanguages$;
  }

  initializeLanguages(): Observable<Language> {
    return this.getAvailableLanguages().pipe(
      switchMap((languages) => {
        const langCodes = languages.map((l) => l.code);
        const firstEnabledLanguage = langCodes[0];
        if (!firstEnabledLanguage) {
          throw new Error('At least one language must be enabled.');
        }

        // Configure available languages - only add if not already present to avoid duplicates
        const currentLangs = this._translate.getLangs();
        const newLangs = langCodes.filter((lang) => !currentLangs.includes(lang));
        if (newLangs.length > 0) {
          this._translate.addLangs(newLangs);
        }

        // Set initial language from localStorage or browser
        const savedLang = localStorage.getItem('app-language');
        const browserLang = this._translate.getBrowserLang();
        const initialLanguage =
          langCodes.find((lang) => lang === savedLang) ??
          langCodes.find((lang) => lang === browserLang) ??
          firstEnabledLanguage;

        this._initialLanguage = initialLanguage;
        this._document.documentElement.lang = initialLanguage;
        return this.catalogs.initialize(initialLanguage, firstEnabledLanguage).pipe(map(() => initialLanguage));
      }),
    );
  }

  private isValidLanguage(lang: string): lang is Language {
    return ['en', 'nl', 'fr', 'de'].includes(lang);
  }
}
