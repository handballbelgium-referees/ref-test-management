import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { of } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Auth } from './auth/services/auth';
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
        provideRouter([{ path: 'ref-test/welcome', children: [] }]),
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

  afterEach(() => {
    localStorage.removeItem('app-language');
    TestBed.resetTestingModule();
  });

  it('keeps issued links usable without selecting a disabled catalog', async () => {
    translate.addLangs(['de']);
    const router = TestBed.inject(Router);
    await router.navigateByUrl('/ref-test/welcome?lang=de');
    await fixture.whenStable();
    expect(router.url).toBe('/ref-test/welcome?lang=de');
    expect(translate.getCurrentLang()).toBe('en');
    expect(localStorage.getItem('app-language')).toBeNull();
    const root = fixture.nativeElement as HTMLElement;
    root.querySelector<HTMLButtonElement>('[aria-label="Language"]')?.click();
    await fixture.whenStable();
    expect(root.querySelectorAll('#language-options button')).toHaveLength(2);
    expect(root.querySelector('#language-options')?.textContent).not.toContain('Deutsch');
    await router.navigateByUrl('/ref-test/welcome?lang=nl');
    await fixture.whenStable();
    expect(translate.getCurrentLang()).toBe('nl');
    expect(localStorage.getItem('app-language')).toBe('nl');
  });

  it('shows the Brussels year in the footer at New Year', () => {
    vi.setSystemTime(new Date('2027-12-31T23:15:00Z'));
    try {
      const current = TestBed.createComponent(App);
      current.detectChanges();
      expect(current.nativeElement.textContent).toContain('Copyright 2028');
    } finally {
      vi.useRealTimers();
    }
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
