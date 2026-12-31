import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { signal } from '@angular/core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { Banner as BannerService } from '../services/banner';
import { Home } from './home';

type AuthenticationState =
  | { status: 'checking' }
  | { status: 'authenticated' }
  | { status: 'unauthenticated' }
  | { status: 'error' };

describe('Home', () => {
  const grants = signal<string[]>([]);
  let fixture: ComponentFixture<Home>;
  let authenticationState: ReturnType<typeof signal<AuthenticationState>>;
  let retryAuthenticationCheck: ReturnType<typeof vi.fn>;
  let login: ReturnType<typeof vi.fn>;

  beforeEach(async () => {
    grants.set([Permissions.Superadmin]);
    authenticationState = signal<AuthenticationState>({ status: 'checking' });
    retryAuthenticationCheck = vi.fn();
    login = vi.fn();
    TestBed.configureTestingModule({
      imports: [Home],
      providers: [
        provideRouter([]),
        provideTranslateService({ fallbackLang: 'en' }),
        {
          provide: Auth,
          useValue: { authenticationState, retryAuthenticationCheck, login },
        },
        {
          provide: PermissionsService,
          useValue: {
            permissions: grants,
            hasPermission: (grant: string) =>
              grants().includes(Permissions.Superadmin) || grants().includes(grant),
          },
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
        home: {
          hero: { login: 'Login' },
          authenticationCheckFailed: {
            title: 'Sign-in status unavailable',
            description: 'Retry the check to continue.',
          },
          actions: {
            title: 'Quick Actions',
            createSession: { description: 'Review participants' },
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

  it('renders each permitted session action as a single focusable card', async () => {
    authenticationState.set({ status: 'authenticated' });
    await fixture.whenStable();

    const root = fixture.nativeElement as HTMLElement;
    const links = Array.from(root.querySelectorAll<HTMLAnchorElement>('a'));
    expect(links.map((link) => link.getAttribute('href'))).toEqual([
      '/ref-tests/create',
      '/ref-tests',
      '/exam-sessions/create',
      '/exam-sessions',
      '/audit-logs',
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
    for (const card of cards) {
      expect(card.tabIndex).toBe(0);
      expect(card.querySelector('a, button, input, select, textarea, [tabindex]')).toBeNull();
    }
    expect(button('Login')).toBeUndefined();
    expect(root.querySelector('[role="alert"]')).toBeNull();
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
