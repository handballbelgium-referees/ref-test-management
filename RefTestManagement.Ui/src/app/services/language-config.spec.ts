import { DOCUMENT } from '@angular/common';
import { TestBed } from '@angular/core/testing';
import { TranslateService } from '@ngx-translate/core';
import { EMPTY, firstValueFrom, NEVER, Observable, of, Subject, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { GetEnabledLanguagesGQL } from '../../../graphql/generated';
import { LanguageConfig } from './language-config';

describe('LanguageConfig', () => {
  let enabledLanguageCodes: string[];
  let fetchLanguages: ReturnType<typeof vi.fn>;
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
    fetchLanguages = vi.fn(() => of({ data: { enabledLanguages: enabledLanguageCodes } }));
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
        {
          provide: GetEnabledLanguagesGQL,
          useValue: { fetch: fetchLanguages },
        },
        { provide: TranslateService, useValue: translateService },
      ],
    });
    TestBed.inject(DOCUMENT).documentElement.lang = '';
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
    localStorage.clear();
  });

  it('uses one ordered, uncached snapshot per app and leaves a running client unchanged', async () => {
    enabledLanguageCodes = ['fr', 'nl', 'fr', 'unknown'];
    const active = TestBed.inject(LanguageConfig);
    await firstValueFrom(active.initializeLanguages());
    enabledLanguageCodes = ['de'];
    languageChanges.next({ lang: 'nl' });
    expect(await firstValueFrom(active.getAvailableLanguages())).toEqual([
      { code: 'fr', name: 'Français' },
      { code: 'nl', name: 'Nederlands' },
    ]);
    await firstValueFrom(active.initializeLanguages());
    expect(TestBed.inject(DOCUMENT).documentElement.lang).toBe('nl');
    expect(fetchLanguages).toHaveBeenCalledTimes(1);
    expect(fetchLanguages).toHaveBeenCalledWith({
      fetchPolicy: 'no-cache', errorPolicy: 'none', context: { queryDeduplication: false },
    });

    const fresh = TestBed.runInInjectionContext(() => new LanguageConfig());
    expect(await firstValueFrom(fresh.initializeLanguages())).toBe('de');
    expect(fetchLanguages).toHaveBeenCalledTimes(2);
    expect(active.initialLanguage).toBe('fr');
  });

  it('resolves a stalled request once and ignores late language changes', async () => {
    vi.useFakeTimers();
    localStorage.setItem('app-language', 'fr');
    const pending = new Subject<unknown>();
    fetchLanguages.mockReturnValue(pending);
    const active = TestBed.inject(LanguageConfig);
    const initializing = firstValueFrom(active.initializeLanguages());
    await vi.advanceTimersByTimeAsync(5_000);
    await expect(initializing).resolves.toBe('fr');
    pending.next({ data: { enabledLanguages: ['de'] } });
    expect(await firstValueFrom(active.getAvailableLanguages())).toEqual([{ code: 'fr', name: 'Français' }]);
    expect(fetchLanguages).toHaveBeenCalledTimes(1);
  });

  it.each([
    { reason: 'transport error', result: throwError(() => new Error('Synthetic failure')) },
    { reason: 'empty stream', result: EMPTY },
    { reason: 'invalid list', result: of({ data: { enabledLanguages: ['unlisted'] } }) },
    { reason: 'partial response', result: of({ error: {}, data: { enabledLanguages: ['fr'] } }) },
  ])('keeps issued links usable after a $reason', async ({ result }) => {
    browserLanguage = 'de';
    fetchLanguages.mockReturnValue(result);
    const active = TestBed.inject(LanguageConfig);
    await expect(firstValueFrom(active.initializeLanguages())).resolves.toBe('de');
    expect(registeredLanguageCodes).toEqual(['de']);
  });

  it('fails with a safe message if the initial translation catalog stalls', async () => {
    vi.useFakeTimers();
    translateService.use = () => NEVER;
    const result = firstValueFrom(TestBed.inject(LanguageConfig).initializeLanguages());
    const rejected = expect(result).rejects.toThrow('Language initialization failed.');
    await vi.advanceTimersByTimeAsync(10_000);
    await rejected;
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
    registeredLanguageCodes.push('en');
    languageChanges.next({ lang: 'en' });

    expect(TestBed.inject(DOCUMENT).documentElement.lang).toBe('fr');
  });
});
