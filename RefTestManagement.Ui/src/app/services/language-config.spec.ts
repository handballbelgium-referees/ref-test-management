import { DOCUMENT } from '@angular/common';
import { TestBed } from '@angular/core/testing';
import { TranslateService } from '@ngx-translate/core';
import { finalize, firstValueFrom, NEVER, Observable, of, Subject, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { GetEnabledLanguagesGQL } from '../../../graphql/generated';
import { CatalogLoader } from './catalog-loader';
import { LanguageConfig } from './language-config';

describe('LanguageConfig', () => {
  let enabledLanguageCodes: string[];
  let browserLanguage: string | undefined;
  let registeredLanguageCodes: string[];
  let fallbackLanguage: string | undefined;
  let usedLanguage: string | undefined;
  let languageChanges: Subject<{ lang: string }>;
  let translateService: {
    onLangChange: Subject<{ lang: string }>;
    getLangs: () => string[];
    addLangs: (languages: string[]) => void;
    setFallbackLang: (language: string) => void;
    getBrowserLang: () => string | undefined;
    use: (language: string) => Observable<unknown>;
  };

  beforeEach(() => {
    localStorage.clear();
    enabledLanguageCodes = ['nl', 'fr'];
    browserLanguage = 'en';
    registeredLanguageCodes = [];
    fallbackLanguage = undefined;
    usedLanguage = undefined;
    languageChanges = new Subject<{ lang: string }>();
    translateService = {
      onLangChange: languageChanges,
      getLangs: () => registeredLanguageCodes,
      addLangs: (languages) => registeredLanguageCodes.push(...languages),
      setFallbackLang: (language) => {
        fallbackLanguage = language;
      },
      getBrowserLang: () => browserLanguage,
      use: (language) => {
        usedLanguage = language;
        return of({});
      },
    };

    TestBed.configureTestingModule({
      providers: [
        LanguageConfig,
        { provide: CatalogLoader, useValue: {
          initialize: (lang: string, fallback: string) => {
            translateService.setFallbackLang(fallback);
            return translateService.use(lang);
          },
        } },
        {
          provide: GetEnabledLanguagesGQL,
          useValue: {
            fetch: vi.fn(() => of({ data: { enabledLanguages: enabledLanguageCodes } })),
          },
        },
        { provide: TranslateService, useValue: translateService },
      ],
    });
    TestBed.inject(DOCUMENT).documentElement.lang = '';
  });

  afterEach(() => {
    vi.useRealTimers();
    TestBed.resetTestingModule();
    localStorage.clear();
  });

  it('uses the first enabled language when the saved and browser languages are disabled', async () => {
    localStorage.setItem('app-language', 'en');
    const languageConfig = TestBed.inject(LanguageConfig);

    const initialLanguage = await firstValueFrom(languageConfig.initializeLanguages());

    expect(initialLanguage).toBe('nl');
    expect(languageConfig.initialLanguage).toBe('nl');
    expect(fallbackLanguage).toBe('nl');
    expect(usedLanguage).toBe('nl');
    expect(TestBed.inject(DOCUMENT).documentElement.lang).toBe('nl');
    expect(registeredLanguageCodes).toEqual(['nl', 'fr']);
  });

  it('waits for the initial translation catalog to load', async () => {
    const translationLoad = new Subject<unknown>();
    translateService.use = (language) => {
      usedLanguage = language;
      return translationLoad;
    };
    const languageConfig = TestBed.inject(LanguageConfig);
    let resolved = false;
    const initialization = firstValueFrom(languageConfig.initializeLanguages()).then((language) => {
      resolved = true;
      return language;
    });

    expect(usedLanguage).toBe('nl');
    expect(resolved).toBe(false);

    translationLoad.next({});

    await expect(initialization).resolves.toBe('nl');
  });

  it('updates the document language when the selected translation changes', async () => {
    const languageConfig = TestBed.inject(LanguageConfig);
    await firstValueFrom(languageConfig.initializeLanguages());

    languageChanges.next({ lang: 'fr' });

    expect(TestBed.inject(DOCUMENT).documentElement.lang).toBe('fr');
  });

  it('retries null data, a 503 and a hung request once for all startup subscribers', async () => {
    vi.useFakeTimers();
    const config = TestBed.inject(LanguageConfig);
    const fetch = vi.mocked(TestBed.inject(GetEnabledLanguagesGQL).fetch);
    fetch.mockReturnValueOnce(of({ data: { enabledLanguages: null } }) as unknown as ReturnType<typeof fetch>)
      .mockReturnValueOnce(throwError(() => ({ status: 503 })))
      .mockReturnValueOnce(NEVER);
    const first = firstValueFrom(config.getAvailableLanguages());
    const second = firstValueFrom(config.initializeLanguages());
    await vi.advanceTimersByTimeAsync(30_000);
    expect((await first).map(l => l.code)).toEqual(['nl', 'fr']);
    expect(await second).toBe('nl');
    expect(fetch).toHaveBeenCalledTimes(4);
    expect(fetch).toHaveBeenCalledWith(expect.objectContaining({ fetchPolicy: 'no-cache' }));
  });

  it('allows a language response up to the five-second per-attempt limit', async () => {
    vi.useFakeTimers();
    const config = TestBed.inject(LanguageConfig);
    const fetch = vi.mocked(TestBed.inject(GetEnabledLanguagesGQL).fetch);
    const stopped = vi.fn();
    fetch.mockReturnValueOnce(NEVER.pipe(finalize(stopped)));
    const result = firstValueFrom(config.getAvailableLanguages());
    await vi.advanceTimersByTimeAsync(4999);
    expect(stopped).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(stopped).toHaveBeenCalledOnce();
    await vi.advanceTimersByTimeAsync(1250);
    await result;
  });

  it('bounds invalid startup responses and never caches an empty list', async () => {
    vi.useFakeTimers();
    enabledLanguageCodes = [];
    const config = TestBed.inject(LanguageConfig);
    const result = expect(firstValueFrom(config.getAvailableLanguages())).rejects.toThrow();
    await vi.advanceTimersByTimeAsync(30_000);
    await result;
    expect(TestBed.inject(GetEnabledLanguagesGQL).fetch).toHaveBeenCalledTimes(4);
    enabledLanguageCodes = ['de'];
    expect(await firstValueFrom(config.initializeLanguages())).toBe('de');
  });

  it.each([401, 403, 400])('stops immediately for HTTP %s', async (status) => {
    const fetch = vi.mocked(TestBed.inject(GetEnabledLanguagesGQL).fetch);
    fetch.mockReturnValueOnce(throwError(() => ({ status })));
    await expect(firstValueFrom(TestBed.inject(LanguageConfig).initializeLanguages())).rejects.toMatchObject({ status });
    expect(fetch).toHaveBeenCalledTimes(1);
  });

  it('does not retry a GraphQL authorization failure', async () => {
    const fetch = vi.mocked(TestBed.inject(GetEnabledLanguagesGQL).fetch);
    const error = { errors: [{ extensions: { code: 'AUTH_NOT_AUTHORIZED' } }] };
    fetch.mockReturnValueOnce(throwError(() => error));
    await expect(firstValueFrom(TestBed.inject(LanguageConfig).initializeLanguages())).rejects.toBe(error);
    expect(fetch).toHaveBeenCalledTimes(1);
  });

  it('propagates a missing translation catalog to the recovery screen', async () => {
    translateService.use = () => throwError(() => new Error('Missing catalog'));
    await expect(firstValueFrom(TestBed.inject(LanguageConfig).initializeLanguages()))
      .rejects.toThrow('Missing catalog');
  });
});
