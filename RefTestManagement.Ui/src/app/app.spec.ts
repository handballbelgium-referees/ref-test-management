/// <reference types="node" />
import { readFileSync } from 'node:fs';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { of, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Auth } from './auth/services/auth';
import { CatalogLoader } from './services/catalog-loader';
import { App } from './app';
import { LanguageConfig } from './services/language-config';
import { PwaUpdate } from './services/pwa-update';

describe('App language selector', () => {
  let fixture: ComponentFixture<App>;
  let translate: TranslateService;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [App],
      providers: [
        provideRouter([]),
        { provide: CatalogLoader, useValue: { activate: (lang: string) => translate.use(lang) } },
        provideTranslateService({ fallbackLang: 'en' }),
        {
          provide: Auth,
          useValue: {
            isAuthenticated: () => false,
            user: () => null,
            login: vi.fn(),
            logout: vi.fn(),
          },
        },
        {
          provide: LanguageConfig,
          useValue: {
            initialLanguage: 'en',
            getAvailableLanguages: () =>
              of([
                { code: 'en', name: 'English' },
                { code: 'nl', name: 'Nederlands' },
              ]),
          },
        },
        { provide: PwaUpdate, useValue: { initializeUpdateCheck: vi.fn() } },
      ],
    });

    translate = TestBed.inject(TranslateService);
    translate.addLangs(['en', 'nl']);
    translate.setTranslation(
      'en',
      {
        app: { title: 'RefTest', page_title: 'RefTest' },
        nav: {
          language: 'Language',
          select_language: 'Switch to {{language}}',
          logout: 'Logout',
        },
        footer: {
          copyright: 'Copyright {{year}}',
          creator: 'Created by the team',
          privacy: 'Privacy',
        },
      },
      true,
    );
    translate.setTranslation('nl', {}, true);
    translate.use('en').subscribe();

    fixture = TestBed.createComponent(App);
    fixture.detectChanges();
  });

  afterEach(() => TestBed.resetTestingModule());

  it('retains the working language and preference on failure, then retries once', () => {
    localStorage.setItem('app-language', 'en');
    const activate = vi.spyOn(TestBed.inject(CatalogLoader), 'activate')
      .mockReturnValueOnce(throwError(() => new Error('offline')));
    const root = fixture.nativeElement as HTMLElement;
    root.querySelector<HTMLButtonElement>('button[aria-label="Language"]')!.click();
    fixture.detectChanges();
    root.querySelector<HTMLButtonElement>('button[aria-label="Switch to Nederlands"]')!.click();
    fixture.detectChanges();
    expect(translate.getCurrentLang()).toBe('en');
    expect(localStorage.getItem('app-language')).toBe('en');
    root.querySelector<HTMLButtonElement>('[role="alert"] button')!.click();
    fixture.detectChanges();
    expect(activate).toHaveBeenCalledTimes(2);
    expect(root.querySelector('[role="alert"]')).toBeNull();
    expect(localStorage.getItem('app-language')).toBe('nl');
    localStorage.removeItem('app-language');
  });

  it('uses native disclosure buttons and restores focus after Escape or selection', async () => {
    const toggle = fixture.nativeElement.querySelector(
      'button[aria-label="Language"]',
    ) as HTMLButtonElement;
    toggle.click();
    fixture.detectChanges();

    const options = fixture.nativeElement.querySelector('#language-options') as HTMLElement;
    const languageButtons = Array.from(
      options.querySelectorAll<HTMLButtonElement>('button'),
    );
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(toggle.getAttribute('aria-controls')).toBe('language-options');
    expect(options.getAttribute('role')).toBeNull();
    expect(languageButtons[0]?.getAttribute('role')).toBeNull();
    expect(languageButtons[0]?.getAttribute('aria-label')).toBe('Switch to English');

    languageButtons[0]?.focus();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('#language-options')).toBeNull();
    expect(document.activeElement).toBe(toggle);

    toggle.click();
    fixture.detectChanges();
    const dutch = fixture.nativeElement.querySelector(
      'button[aria-label="Switch to Nederlands"]',
    ) as HTMLButtonElement;
    dutch.click();
    fixture.detectChanges();

    await vi.waitFor(() => expect(translate.getCurrentLang()).toBe('nl'));
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(document.activeElement).toBe(toggle);
  }, 15_000);
});

describe('touch accessibility', () => {
  it('keeps the responsive viewport zoomable after startup', async () => {
    const index = readFileSync('src/index.html', 'utf8');
    const startup = readFileSync('src/main.ts', 'utf8');
    expect(startup).not.toMatch(/user-scalable|maximum-scale|documentElement\.style\.width/i);
    const page = new DOMParser().parseFromString(index, 'text/html');
    const viewports = page.querySelectorAll<HTMLMetaElement>('meta[name="viewport"]');
    expect(viewports).toHaveLength(1);
    expect(viewports[0].content).toContain('width=device-width');
    expect(viewports[0].content).not.toMatch(/maximum-scale|user-scalable/i);
  });
});
