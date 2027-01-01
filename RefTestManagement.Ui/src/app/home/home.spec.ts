import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { signal } from '@angular/core';
import { of } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { StaffSession } from '../auth/services/staff-session';
import { Banner as BannerService } from '../services/banner';
import { FeatureCapabilities } from '../services/feature-capabilities';
import { LanguageConfig } from '../services/language-config';
import { Home } from './home';

type AuthenticationState =
  | { status: 'checking' }
  | { status: 'authenticated' }
  | { status: 'unauthenticated' }
  | { status: 'error' };

describe('Home', () => {
  const grants = signal<string[]>([]);
  const disabled = signal<string[]>([]);
  let fixture: ComponentFixture<Home>;
  let authenticationState: ReturnType<typeof signal<AuthenticationState>>;
  let retryAuthenticationCheck: ReturnType<typeof vi.fn>;
  let login: ReturnType<typeof vi.fn>;

  beforeEach(async () => {
    grants.set([Permissions.Superadmin]);
    disabled.set([]);
    authenticationState = signal<AuthenticationState>({ status: 'checking' });
    retryAuthenticationCheck = vi.fn();
    login = vi.fn();
    TestBed.configureTestingModule({
      imports: [Home],
      providers: [
        provideRouter([]),
        {
          provide: FeatureCapabilities,
          useValue: { has: (action: string) => !disabled().includes(action) },
        },
        provideTranslateService({ fallbackLang: 'en' }),
        {
          provide: LanguageConfig,
          useValue: {
            getAvailableLanguages: () => of([
              { code: 'fr', name: 'Français' },
              { code: 'nl', name: 'Nederlands' },
            ]),
          },
        },
        {
          provide: Auth,
          useValue: { authenticationState, retryAuthenticationCheck, login },
        },
        {
          provide: StaffSession,
          useValue: { viewer: () => ({ grants: grants() }) },
        },
        {
          provide: BannerService,
          useValue: {
            banners: signal([]),
            dismiss: vi.fn(),
            executeAction: vi.fn(),
          },
        },
      ],
    });

    const translate = TestBed.inject(TranslateService);
    translate.setTranslation(
      'en',
      {
        common: { retry: 'Retry' },
        examDirectory: { create: 'Create session', browse: 'Browse sessions' },
        settings: { title: 'Application settings', shortcut: 'Check the current defaults' },
        mailboxReview: { title: 'Mailbox review', description: 'Review one address' },
        home: {
          hero: { login: 'Login' },
          about: { description: '{{count}} languages · {{languages}}' },
          authenticationCheckFailed: {
            title: 'Sign-in status unavailable',
            description: 'Retry the check to continue.',
          },
          actions: {
            title: 'Quick Actions',
            createSession: { description: 'Review participants' },
            manageGroups: { title: 'Participant groups', description: 'Maintain contacts' },
            browseSessions: { description: 'Check progress' },
          },
        },
      },
      true,
    );
    await new Promise<void>((resolve) => translate.use('en').subscribe(() => resolve()));
    fixture = TestBed.createComponent(Home);
  });

  afterEach(() => {
    TestBed.resetTestingModule();
  });

  function button(label: string): HTMLButtonElement | undefined {
    const nativeElement = fixture.nativeElement as HTMLElement;
    return Array.from(nativeElement.querySelectorAll<HTMLButtonElement>('button')).find(
      (element) => element.textContent?.trim() === label,
    );
  }

  it('describes only the enabled languages in their configured order', async () => {
    authenticationState.set({ status: 'unauthenticated' });
    await fixture.whenStable();
    expect(fixture.nativeElement.textContent).toContain('2 languages · Français, Nederlands');
  });

  it('renders each permitted shortcut as a single focusable card', async () => {
    authenticationState.set({ status: 'authenticated' });
    await fixture.whenStable();

    const root = fixture.nativeElement as HTMLElement;
    const links = Array.from(root.querySelectorAll<HTMLAnchorElement>('a'));
    expect(links.map((link) => link.getAttribute('href'))).toEqual([
      '/ref-tests/create',
      '/ref-tests',
      '/exam-sessions/create',
      '/exam-sessions',
      '/participant-groups',
      '/audit-logs',
      '/settings',
    ]);

    const cards = links.filter((link) => link.pathname.startsWith('/exam-sessions'));
    expect(cards.map((card) => card.querySelector('h3')?.textContent?.trim())).toEqual([
      'Create session',
      'Browse sessions',
    ]);
    expect(cards.map((card) => card.querySelector('p')?.textContent?.trim())).toEqual([
      'Review participants',
      'Check progress',
    ]);
    for (const card of links) {
      expect(card.tabIndex).toBe(0);
      expect(card.querySelector('a, button, input, select, textarea, [tabindex]')).toBeNull();
    }
    expect(button('Login')).toBeUndefined();
    expect(root.querySelector('[role="alert"]')).toBeNull();
  });

  it('keeps mailbox review available with its explicit grant alone and removes it when revoked', async () => {
    const root = fixture.nativeElement as HTMLElement;
    authenticationState.set({ status: 'authenticated' });
    disabled.set(['CreateStandalone', 'CreateSessions', 'ManageParticipantGroups', 'AuditBrowser']);
    grants.set([Permissions.Privacy.ReviewMailbox]);
    await fixture.whenStable();
    const card = root.querySelector<HTMLAnchorElement>('a[href="/mailbox-review"]');
    expect(root.querySelectorAll('a')).toHaveLength(1);
    expect(card?.tabIndex).toBe(0);
    expect(card?.querySelector('h3')?.textContent?.trim()).toBe('Mailbox review');
    expect(card?.querySelector('p')?.textContent?.trim()).toBe('Review one address');
    expect(card?.querySelector('svg')?.getAttribute('aria-hidden')).toBe('true');

    grants.set(['privacy:*']);
    await fixture.whenStable();
    expect(card?.isConnected).toBe(false);
    expect(root.textContent).not.toContain('Quick Actions');
  });

  it('shows group maintenance only with both grants and the management action', async () => {
    const root = fixture.nativeElement as HTMLElement;
    const groups = Permissions.ParticipantGroups;
    const card = () => root.querySelector('a[href="/participant-groups"]');
    authenticationState.set({ status: 'authenticated' });
    grants.set([groups.View, groups.Edit]);
    disabled.set(['ImportParticipantGroups']);
    await fixture.whenStable();
    expect(root.querySelectorAll('a')).toHaveLength(1);
    expect(card()?.querySelector('h3')?.textContent?.trim()).toBe('Participant groups');
    expect(card()?.querySelector('p')?.textContent?.trim()).toBe('Maintain contacts');
    expect(card()?.querySelector('svg')?.getAttribute('aria-hidden')).toBe('true');

    disabled.set(['ManageParticipantGroups']);
    await fixture.whenStable();
    expect(root.textContent).not.toContain('Quick Actions');
    disabled.set([]);
    for (const grant of [groups.View, groups.Edit]) {
      grants.set([grant, Permissions.RefTests.Create]);
      await fixture.whenStable();
      expect(card()).toBeNull();
    }
  });

  it('shows the shortcut to a settings-only viewer and removes it on view loss', async () => {
    const root = fixture.nativeElement as HTMLElement;
    authenticationState.set({ status: 'authenticated' });
    grants.set([Permissions.Settings.View]);
    await fixture.whenStable();
    const shortcut = root.querySelector('a[href="/settings"]');
    expect(root.querySelectorAll('a')).toHaveLength(1);
    expect(shortcut?.querySelector('h3')?.textContent?.trim()).toBe('Application settings');
    expect(shortcut?.querySelector('p')?.textContent?.trim()).toBe('Check the current defaults');
    expect(shortcut?.querySelector('svg')?.getAttribute('aria-hidden')).toBe('true');

    grants.set([Permissions.Settings.Edit]);
    await fixture.whenStable();
    expect(root.querySelector('a[href="/settings"]')).toBeNull();
    expect(root.textContent).not.toContain('Quick Actions');
  });

  it('distinguishes browsing, creation and standalone access as grants change', async () => {
    const ref = Permissions.RefTests;
    const root = fixture.nativeElement as HTMLElement;
    authenticationState.set({ status: 'authenticated' });
    grants.set([ref.ViewList, ref.ViewExamSessions, ref.Create, ref.CreateExamSession]);
    await fixture.whenStable();
    expect(root.querySelector('a[href="/exam-sessions"]')).not.toBeNull();
    expect(root.querySelector('a[href="/exam-sessions/create"]')).toBeNull();

    grants.set([ref.ViewList, ref.ViewExamSession, ref.Create, ref.CreateExamSession]);
    await fixture.whenStable();
    expect(root.querySelector('a[href="/exam-sessions"]')).toBeNull();
    expect(root.querySelector('a[href="/exam-sessions/create"]')).not.toBeNull();

    grants.set([ref.Create, ref.ViewExamSessions, ref.CreateExamSession]);
    await fixture.whenStable();
    expect(root.querySelector('a[href^="/exam-sessions"]')).toBeNull();
    expect(root.querySelector('a[href="/ref-tests/create"]')).not.toBeNull();
  });

  it('updates independent creation links while preserving access to existing sessions and settings', async () => {
    authenticationState.set({ status: 'authenticated' });
    const root = fixture.nativeElement as HTMLElement;
    disabled.set(['CreateStandalone']);
    await fixture.whenStable();
    expect(root.querySelector('a[href="/ref-tests/create"]')).toBeNull();
    expect(root.querySelector('a[href="/exam-sessions/create"]')).not.toBeNull();
    disabled.set(['CreateSessions', 'CreateStandalone', 'AuditBrowser']);
    await fixture.whenStable();
    expect(root.querySelector('a[href="/audit-logs"]')).toBeNull();
    expect(root.querySelector('a[href$="/create"]')).toBeNull();
    expect(root.querySelector('a[href="/exam-sessions"]')).not.toBeNull();
    expect(root.querySelector('a[href="/settings"]')).not.toBeNull();
    grants.set([Permissions.RefTests.Create]);
    await fixture.whenStable();
    expect(root.textContent).not.toContain('Quick Actions');
    disabled.set([]);
    await fixture.whenStable();
    expect(root.querySelector('a[href="/ref-tests/create"]')).not.toBeNull();
  });

  it('shows login only after the check confirms the user is unauthenticated', () => {
    authenticationState.set({ status: 'unauthenticated' });
    fixture.detectChanges();

    button('Login')?.click();

    expect(login).toHaveBeenCalledOnce();
    expect(fixture.nativeElement.querySelector('a[href^="/exam-sessions"]')).toBeNull();
    expect(fixture.nativeElement.querySelector('[role="alert"]')).toBeNull();
  });

  it('offers retry on failure and recovers without showing a misleading login action', () => {
    authenticationState.set({ status: 'error' });
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('[role="alert"]')?.textContent).toContain(
      'Sign-in status unavailable',
    );
    expect(button('Login')).toBeUndefined();

    button('Retry')?.click();
    expect(retryAuthenticationCheck).toHaveBeenCalledOnce();

    authenticationState.set({ status: 'checking' });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('.animate-spin')).not.toBeNull();
    expect(button('Login')).toBeUndefined();

    authenticationState.set({ status: 'authenticated' });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[role="alert"]')).toBeNull();
    expect(fixture.nativeElement.querySelector('a[href="/ref-tests/create"]')).not.toBeNull();
    expect(button('Login')).toBeUndefined();
  });
});
