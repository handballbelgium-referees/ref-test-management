import { inject, Service } from '@angular/core';
import { provideTranslateService, TranslateLoader, TranslateService } from '@ngx-translate/core';
import { provideTranslateHttpLoader } from '@ngx-translate/http-loader';
import { catchError, forkJoin, map, of, switchMap, tap, timeout } from 'rxjs';

export function provideCatalogs() {
  return provideTranslateService({
    loader: provideTranslateHttpLoader({
      prefix: '/i18n/',
      suffix: '.json',
      enforceLoading: true,
      failOnError: true,
    }),
  });
}

const required = [
  'app.page_title', 'app.title', 'home.hero.title', 'home.hero.login',
  'cookieBanner.accept', 'ref_test.page_title', 'app.language_failed', 'common.retry',
];

@Service()
export class CatalogLoader {
  private readonly loader = inject(TranslateLoader);
  private readonly translate = inject(TranslateService);
  private readonly loaded = new Set<string>();

  // Inspect the actual response before changing ngx-translate's current language.
  // An empty dictionary would otherwise count as a successful language change.
  private prepare(lang: string) {
    if (this.loaded.has(lang)) return of(lang);
    return this.loader.getTranslation(lang).pipe(
      timeout(10_000),
      tap((catalog) => {
        for (const path of required) {
          const value = path.split('.').reduce<unknown>((node, key) =>
            node && typeof node === 'object' && Object.hasOwn(node, key)
              ? (node as Record<string, unknown>)[key] : undefined, catalog);
          if (typeof value !== 'string' || !value.trim() || value === path) {
            throw new Error('Incomplete translation catalog');
          }
        }
        this.translate.setTranslation(lang, catalog);
        this.loaded.add(lang);
      }),
      map(() => lang),
    );
  }

  initialize(selected: string, fallback: string) {
    // Both requests share the same start time. A broken default must not
    // prevent a valid selection from booting, or mask a broken selection.
    return forkJoin({
      active: this.prepare(selected),
      backup: selected === fallback ? of(selected) :
        this.prepare(fallback).pipe(catchError(() => of(selected))),
    }).pipe(
      switchMap(({ backup }) => this.translate.setFallbackLang(backup)),
      switchMap(() => this.translate.use(selected)),
    );
  }

  activate(lang: string) {
    return this.prepare(lang).pipe(switchMap(() => this.translate.use(lang)));
  }
}
