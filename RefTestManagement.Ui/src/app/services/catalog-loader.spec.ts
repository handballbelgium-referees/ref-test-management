/// <reference types="node" />
import { readFileSync } from 'node:fs';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { TranslateService } from '@ngx-translate/core';
import { firstValueFrom, Subject, switchMap } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { hasMessages, requiredMessages } from './required-messages';
import { CatalogLoader, provideCatalogs } from './catalog-loader';

describe('production catalog provider', () => {
  let http: HttpTestingController;
  let loader: CatalogLoader;
  let translate: TranslateService;
  const catalog = (lang: string) => JSON.parse(readFileSync('public/i18n/' + lang + '.json', 'utf8'));
  const request = (lang: string) => http.expectOne(r => r.url.startsWith('/i18n/' + lang + '.json'));

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideCatalogs()],
    });
    loader = TestBed.inject(CatalogLoader);
    translate = TestBed.inject(TranslateService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    vi.useRealTimers();
    http.verify();
  });

  for (const lang of ['en', 'fr', 'nl', 'de']) {
    it.each(requiredMessages)('rejects ' + lang + ' without %s and accepts the repaired response', async path => {
      const data = catalog(lang);
      const parts = path.split('.');
      const key = parts.pop()!;
      const parent = parts.reduce((node, part) => node[part], data);
      delete parent[key];
      const failed = firstValueFrom(loader.initialize(lang, lang));
      request(lang).flush(data);
      await expect(failed).rejects.toThrow('Incomplete translation catalog');
      expect(translate.getCurrentLang()).toBeFalsy();
      const repaired = firstValueFrom(loader.initialize(lang, lang));
      request(lang).flush(catalog(lang));
      await repaired;
      expect(translate.instant(path)).not.toBe(path);
    });

    it.each([404, 503, 'html', 'malformed', 'empty', 'partial', 'blank', 'wrong type', 'timeout'])(
      'rejects ' + lang + ' %s even with a healthy fallback', async (failure) => {
        vi.useFakeTimers();
        const backup = lang === 'en' ? 'fr' : 'en';
        const failed = expect(firstValueFrom(loader.initialize(lang, backup))).rejects.toBeDefined();
        request(backup).flush(catalog(backup));
        const active = request(lang);
        if (typeof failure === 'number') active.flush(null, { status: failure, statusText: 'Unavailable' });
        else if (failure === 'timeout') {
          await vi.advanceTimersByTimeAsync(9_999);
          expect(active.cancelled).toBe(false);
          await vi.advanceTimersByTimeAsync(1);
          expect(active.cancelled).toBe(true);
        } else {
          const data = catalog(lang);
          data.home.hero.login = failure === 'blank' ? ' ' : failure === 'wrong type' ? 42 : undefined;
          active.flush(failure === 'empty' ? {} : failure === 'html' ? '<html>' :
            failure === 'malformed' ? '{' : data);
        }
        await failed;
        expect(translate.getCurrentLang()).toBeFalsy();
      });
  }

  it('uses the selected dictionary when the default fails', async () => {
    const ready = firstValueFrom(loader.initialize('de', 'en'));
    request('en').flush(null, { status: 503, statusText: 'Unavailable' });
    request('de').flush(catalog('de'));
    await ready;
    expect(translate.getFallbackLang()).toBe('de');
    expect(translate.instant('app.title')).toBe(catalog('de').app.title);
  });

  it('deduplicates initial loading and cancels stale switches before activation', async () => {
    const ready = firstValueFrom(loader.initialize('fr', 'fr'));
    request('fr').flush(catalog('fr'));
    await ready;
    const changes = new Subject<string>();
    const result = firstValueFrom(changes.pipe(switchMap(lang => loader.activate(lang))));
    changes.next('en');
    const obsolete = request('en');
    changes.next('nl');
    expect(obsolete.cancelled).toBe(true);
    request('nl').flush({});
    await expect(result).rejects.toThrow();
    expect(translate.getCurrentLang()).toBe('fr');
    const retry = firstValueFrom(loader.activate('nl'));
    request('nl').flush(catalog('nl'));
    await retry;
    expect(translate.getCurrentLang()).toBe('nl');
  });
});

it('refuses inherited values, malformed parents and invalid recovery text', () => {
  const path = 'home.accessDenied';
  for (const value of [null, ' ', false, 1, {}, [], '  ' + path + '  ']) {
    expect(hasMessages({ home: { accessDenied: value } }, [path])).toBe(false);
  }
  for (const home of [null, [], 1, Object.create({ accessDenied: 'Denied' })]) {
    expect(hasMessages({ home }, [path])).toBe(false);
  }
});
