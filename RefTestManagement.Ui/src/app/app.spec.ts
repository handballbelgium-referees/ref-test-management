import { signal } from '@angular/core';
import { Permissions } from './auth/models/permissions';
import { StaffSession } from './auth/services/staff-session';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { of } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Auth } from './auth/services/auth';
import { App } from './app';
import { routes } from './app.routes';
import { CookieBanner } from './cookie-banner/cookie-banner';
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
            session: {
              phase: () => 'anonymous', viewer: () => null, notice: () => null, locked: () => true,
              onShield: () => () => {}, onRetire: () => () => {},
            },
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

describe('Staff view isolation', () => {
  const phase = signal<'ready' | 'unavailable' | 'retired' | 'checking'>('ready');
  let shield: (locked: boolean) => void;
  let retire: () => void;
  let fixture: ComponentFixture<App>;
  let router: Router;
  let root: HTMLElement;
  const retry = vi.fn();
  const grants = signal<string[]>([]);
  const marker = 'data-staff-private';

  beforeEach(async () => {
    grants.set([Permissions.Settings.View]);
    phase.set('ready');
    retry.mockClear();
    const session = {
      phase, viewer: () => phase() === 'retired' ? null : { grants: grants() }, notice: signal(null),
      verify: async () => phase() === 'ready',
      locked: () => phase() !== 'ready', fresh: () => phase() === 'ready',
      onShield: (callback: typeof shield) => { shield = callback; return () => {}; },
      onRetire: (callback: typeof retire) => { retire = callback; return () => {}; },
    };
    TestBed.configureTestingModule({
      imports: [App],
      providers: [
        provideRouter([
          { path: '', children: [] },
          { path: 'settings', data: { staffAccess: { permissions: ['settings:view'] } }, children: [] },
          {
            ...routes.find(route => route.path === 'mailbox-review')!,
            loadComponent: async () => CookieBanner,
          },
          { path: 'privacy/export-request', component: CookieBanner },
          { path: 'ref-test/take', component: CookieBanner, canDeactivate: [() => false] },
        ]),
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: Auth, useValue: {
          session, isAuthenticated: () => phase() !== 'retired', authenticationState$: of({ status: 'authenticated' }),
          user: () => phase() === 'retired' ? null : { name: 'Synthetic' },
          signingOut: () => false, logoutFailed: () => false, retryAuthenticationCheck: retry,
        } },
        { provide: StaffSession, useValue: session },
        { provide: LanguageConfig, useValue: {
          initialLanguage: 'en', getAvailableLanguages: () => of([{ code: 'en', name: 'English' }]),
        } },
        { provide: PwaUpdate, useValue: { initializeUpdateCheck: vi.fn() } },
      ],
    });
    TestBed.inject(TranslateService).use('en').subscribe();
    fixture = TestBed.createComponent(App);
    root = fixture.nativeElement;
    router = TestBed.inject(Router);
    fixture.detectChanges();
    await router.navigateByUrl('/settings');
    await fixture.whenStable();
  });

  afterEach(() => TestBed.resetTestingModule());

  it('releases the native modal trap immediately and restores the same form only after verification', async () => {
    const view = root.querySelector<HTMLElement>('main [' + marker + ']')!;
    const dialog = document.createElement('dialog');
    const input = document.createElement('input');
    input.value = 'Synthetic draft';
    dialog.append(input);
    view.append(dialog);
    dialog.open = true;
    dialog.close = vi.fn(() => { dialog.open = false; });
    dialog.showModal = vi.fn(() => { dialog.open = true; });
    input.focus();
    phase.set('unavailable');
    shield(true);
    expect(view.hidden && view.inert).toBe(true);
    expect(root.querySelector<HTMLElement>('header [' + marker + ']')!.hidden).toBe(true);
    expect(dialog.open).toBe(false);
    await fixture.whenStable();
    const retryButton = root.querySelector<HTMLButtonElement>('[data-session-status] button')!;
    retryButton.click();
    expect(retry).toHaveBeenCalledOnce();
    expect(dialog.open).toBe(false);
    phase.set('ready');
    shield(false);
    await fixture.whenStable();
    expect(view.hidden || view.inert).toBe(false);
    expect(dialog.showModal).toHaveBeenCalledOnce();
    expect(input.value).toBe('Synthetic draft');
    expect(document.activeElement).toBe(input);
  });

  it('destroys a retired private view, replaces the route and never restores the old profile', async () => {
    const old = root.querySelector<HTMLElement>('main [' + marker + ']')!;
    phase.set('retired');
    shield(true);
    retire();
    await fixture.whenStable();
    expect(router.url).toBe('/');
    expect(old.isConnected).toBe(false);
    expect(root.textContent).not.toContain('Synthetic');
    expect(root.textContent).toContain('staffSession.ended');
  });

  it('drops the protected route on verified access loss', async () => {
    const view = root.querySelector<HTMLElement>('main [' + marker + ']')!;
    grants.set([]);
    await fixture.whenStable();
    expect(router.url).toBe('/');
    expect(view.isConnected).toBe(false);
  });

  it('checks the explicit mailbox grant on direct navigation and destroys the mounted view on revocation', async () => {
    grants.set([Permissions.Superadmin, 'privacy:*']);
    await router.navigateByUrl('/mailbox-review');
    await fixture.whenStable();
    expect(router.url).toBe('/');

    grants.set([Permissions.Privacy.ReviewMailbox]);
    await router.navigateByUrl('/mailbox-review');
    await fixture.whenStable();
    expect(router.url).toBe('/mailbox-review');
    const view = root.querySelector<HTMLElement>('main [' + marker + ']')!;
    expect(view.hidden || view.inert).toBe(false);
    grants.set([Permissions.Superadmin]);
    await fixture.whenStable();
    expect(view.isConnected).toBe(false);
    expect(router.url).toBe('/');
  });

  it('blocks stale private input synchronously before rendering the shield', () => {
    const view = root.querySelector<HTMLElement>('main [' + marker + ']')!;
    const input = document.createElement('input');
    view.append(input);
    const receive = vi.fn();
    phase.set('checking');
    for (const type of ['keydown', 'beforeinput', 'click', 'copy', 'submit']) {
      input.addEventListener(type, receive);
      const event = new Event(type, { bubbles: true, cancelable: true });
      expect(input.dispatchEvent(event), type).toBe(false);
    }
    expect(receive).not.toHaveBeenCalled();
  });

  it('keeps a privacy request usable while the staff identity is unavailable or retired', async () => {
    await router.navigateByUrl('/privacy/export-request');
    await fixture.whenStable();
    const outlet = root.querySelector('router-outlet');
    for (const next of ['unavailable', 'retired'] as const) {
      phase.set(next);
      shield(true);
      if (next === 'retired') retire();
      await fixture.whenStable();
      expect(router.url).toBe('/privacy/export-request');
      expect(root.querySelector('router-outlet')).toBe(outlet);
      expect(outlet?.closest('[inert], [hidden]')).toBeNull();
      expect(root.querySelector('[data-session-status]')).toBeNull();
    }
  });

  it('keeps an active public exam visible during a staff sign-out', async () => {
    await router.navigateByUrl('/ref-test/take');
    await fixture.whenStable();
    const outlet = root.querySelector('router-outlet');
    expect(await router.navigateByUrl('/settings')).toBe(false);
    expect(router.url).toBe('/ref-test/take');
    phase.set('retired');
    shield(true);
    retire();
    await fixture.whenStable();
    expect(router.url).toBe('/ref-test/take');
    expect(root.querySelector('router-outlet')).toBe(outlet);
    expect(outlet?.closest('[inert], [hidden]')).toBeNull();
    expect(root.querySelector('[data-session-status]')).toBeNull();
  });
});
