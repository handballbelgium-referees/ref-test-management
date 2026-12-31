import { DOCUMENT } from '@angular/common';
import { DestroyRef, Service, inject } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { TranslateService } from '@ngx-translate/core';
import {
  catchError, defer, first, map, Observable, of, shareReplay, switchMap, throwError, timeout,
} from 'rxjs';
import { GetEnabledLanguagesGQL } from '../../../graphql/generated';

export type Language = 'en' | 'nl' | 'fr' | 'de';

export interface ILanguageInfo {
  code: Language;
  name: string;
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
  private readonly _translate = inject(TranslateService);
  private _initialLanguage: Language | undefined;
  private _enabled: Language[] = [];

  // One bounded request per application. A running exam keeps its original menu until reload.
  private readonly _availableLanguages$ = defer(() => this._getEnabledLanguagesGQL.fetch({
    fetchPolicy: 'no-cache',
    errorPolicy: 'none',
    context: { queryDeduplication: false },
  })).pipe(
    first(),
    timeout(5_000),
    map(result => result.error ? [] : result.data?.enabledLanguages ?? []),
    catchError(() => of<string[]>([])),
    map(codes => {
      const supported = Array.isArray(codes)
        ? codes.filter((code): code is Language => typeof code === 'string' && Object.hasOwn(LANGUAGE_NAMES, code))
        : [];
      const enabled = [...new Set(supported)];
      // Keep issued links usable during an outage without offering every bundled language.
      if (!enabled.length) enabled.push(this.preferredLanguage(Object.keys(LANGUAGE_NAMES) as Language[]));
      return enabled.map(code => ({ code, name: LANGUAGE_NAMES[code] }));
    }),
    shareReplay(1),
  );

  constructor() {
    this._translate.onLangChange
      .pipe(takeUntilDestroyed(this._destroyRef))
      .subscribe(({ lang }) => {
        if (this._enabled.some(code => code === lang)) {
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
    return this._availableLanguages$;
  }

  initializeLanguages(): Observable<Language> {
    return this._initialization$;
  }

  private readonly _initialization$ = this._availableLanguages$.pipe(
    switchMap(languages => {
      this._enabled = languages.map(language => language.code);
      const registered = this._translate.getLangs();
      const missing = this._enabled.filter(code => !registered.includes(code));
      if (missing.length) this._translate.addLangs(missing);
      this._translate.setFallbackLang(this._enabled[0]);

      const initial = this.preferredLanguage(this._enabled);
      this._initialLanguage = initial;
      this._document.documentElement.lang = initial;
      return this._translate.use(initial).pipe(first(), timeout(10_000), map(() => initial));
    }),
    catchError(() => throwError(() => new Error('Language initialization failed.'))),
    shareReplay(1),
  );

  private preferredLanguage(enabled: Language[]): Language {
    const saved = localStorage.getItem('app-language');
    const browser = this._translate.getBrowserLang();
    return enabled.find(code => code === saved) ?? enabled.find(code => code === browser) ?? enabled[0];
  }
}
