import { Component, computed, signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { firstValueFrom, of } from 'rxjs';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { routes } from '../app.routes';
import { Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { ExamSessionData } from './exam-session-data';
import { ExamSessionList } from './exam-session-list';

const ref = Permissions.RefTests;
const grants = signal<string[]>([]);
const permissions = {
  permissions: grants,
  hasPermission: (grant: string) => grants().includes(grant),
};

const first = {
  id: '10203040-0000-0000-0000-000000000001',
  name: 'Morning',
  title: 'Winter',
  createdAtUtc: '2026-01-03T08:30:00Z',
  rosterLockedAtUtc: null as string | null,
};
const second = {
  ...first,
  id: '20304050-0000-0000-0000-000000000002',
  rosterLockedAtUtc: '2026-01-03T09:30:00Z',
};

function page(nodes = [first], endCursor: string | null = null) {
  return {
    nodes,
    totalCount: nodes.length,
    pageInfo: { hasNextPage: !!endCursor, endCursor },
  };
}

describe('ExamSessionList', () => {
  let fixture: ComponentFixture<ExamSessionList>;
  let root: HTMLElement;
  const online = signal(true);
  const signedIn = signal(true);
  const invalidated = signal(0);
  const directory = vi.fn<(after: string | null) => Promise<ReturnType<typeof page>>>();

  beforeEach(async () => {
    directory.mockReset().mockResolvedValue(page());
    grants.set([ref.ViewList, ref.ViewExamSessions]);
    online.set(true);
    signedIn.set(true);
    invalidated.set(0);
    TestBed.configureTestingModule({
      imports: [ExamSessionList],
      providers: [
        provideRouter([]),
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: PermissionsService, useValue: permissions },
        {
          provide: ExamSessionData,
          useValue: {
            online,
            invalidated,
            accessKey: computed(() => (signedIn() ? grants().join('|') : '')),
            directory,
          },
        },
      ],
    });
    const translate = TestBed.inject(TranslateService);
    await firstValueFrom(translate.use('en'));
    fixture = TestBed.createComponent(ExamSessionList);
    root = fixture.nativeElement;
  });

  it('distinguishes same-name sessions and exposes links only with the corresponding grants', async () => {
    directory.mockResolvedValue(page([first, second]));
    await fixture.whenStable();
    expect(root.querySelectorAll('li')).toHaveLength(2);
    expect(root.textContent).toContain(first.title);
    expect(root.textContent).toContain('10203040');
    expect(root.textContent).toContain('20304050');
    expect(root.textContent).toContain('examDirectory.locked');
    expect(root.textContent).toContain('examDirectory.open');
    expect(root.querySelector('a[href^="/exam-sessions"]')).toBeNull();

    grants.update((current) => [...current, ref.ViewExamSession, ref.Create, ref.CreateExamSession]);
    await fixture.whenStable();
    expect(root.querySelector(`a[href="/exam-sessions/${first.id}"]`)).not.toBeNull();
    expect(root.querySelector(`a[href="/exam-sessions/${second.id}"]`)).not.toBeNull();
    expect(root.querySelector('a[href="/exam-sessions/create"]')).not.toBeNull();
  });

  it('uses the returned cursor, refetches previous pages and moves focus to the heading', async () => {
    directory.mockResolvedValueOnce(page([first], 'opaque+/=')).mockResolvedValueOnce(page([second]));
    await fixture.whenStable();
    root.querySelector<HTMLButtonElement>('nav button:last-child')!.click();
    await fixture.whenStable();
    expect(document.activeElement).toBe(root.querySelector('h1'));
    expect(root.textContent).toContain('20304050');
    root.querySelector<HTMLButtonElement>('nav button:first-child')!.click();
    await fixture.whenStable();
    expect(directory.mock.calls).toEqual([[null], ['opaque+/='], [null]]);
    expect(root.textContent).toContain('10203040');
  });

  it('refreshes manually, on invalidation and after reconnect without retaining offline data', async () => {
    await fixture.whenStable();
    expect(root.querySelector('time')).not.toBeNull();
    root.querySelector('button')!.click();
    await fixture.whenStable();
    invalidated.update((value) => value + 1);
    await fixture.whenStable();
    expect(directory).toHaveBeenCalledTimes(3);
    online.set(false);
    await fixture.whenStable();
    expect(root.textContent).toContain('examDirectory.offline');
    expect(root.textContent).not.toContain(first.name);
    online.set(true);
    invalidated.update((value) => value + 1);
    await fixture.whenStable();
    expect(directory).toHaveBeenCalledTimes(4);
  });

  it('discards an in-flight response on sign-out and blocks reads after permission loss', async () => {
    let finish!: (value: ReturnType<typeof page>) => void;
    directory.mockReturnValueOnce(new Promise((resolve) => (finish = resolve)));
    TestBed.tick();
    expect(root.textContent).toContain('examDirectory.loading');
    signedIn.set(false);
    TestBed.tick();
    finish(page());
    await fixture.whenStable();
    expect(root.textContent).not.toContain(first.name);
    expect(root.textContent).toContain('examDirectory.denied');

    grants.set([ref.ViewExamSessions]);
    signedIn.set(true);
    await fixture.whenStable();
    expect(directory).toHaveBeenCalledTimes(1);
    expect(root.querySelector('li')).toBeNull();
  });

  it('distinguishes empty, failed and revoked responses and clears any prior directory', async () => {
    directory
      .mockResolvedValueOnce(page([]))
      .mockRejectedValueOnce(new Error('Unavailable'))
      .mockResolvedValueOnce(page())
      .mockRejectedValueOnce(new Error('EXAM_SESSION_DENIED'));
    await fixture.whenStable();
    expect(root.textContent).toContain('examDirectory.empty');
    for (const label of ['examDirectory.failed', first.name, 'examDirectory.denied']) {
      root.querySelector('button')!.click();
      await fixture.whenStable();
      expect(root.textContent).toContain(label);
    }
    expect(root.querySelector('[role="alert"]')).not.toBeNull();
    expect(root.textContent).not.toContain(first.name);
  });
});

// Exercise the production route guards without starting any GraphQL operations.
@Component({ template: '' })
class Destination {}

describe('Exam session routes', () => {
  it.each([
    { url: '/exam-sessions', required: [ref.ViewList, ref.ViewExamSessions] },
    { url: '/exam-sessions/id', required: [ref.ViewList, ref.ViewExamSession] },
    {
      url: '/exam-sessions/create',
      required: [ref.ViewList, ref.ViewExamSession, ref.Create, ref.CreateExamSession],
    },
  ])('requires every grant for $url', async ({ url, required }) => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([
          { path: '', component: Destination },
          ...routes
            .filter(({ path }) => path?.startsWith('exam-sessions'))
            .map(({ path, canActivate }) => ({ path, canActivate, component: Destination })),
        ]),
        { provide: PermissionsService, useValue: permissions },
        { provide: Auth, useValue: { authenticationState$: of({ status: 'authenticated' }) } },
      ],
    });
    const harness = await RouterTestingHarness.create();
    const router = TestBed.inject(Router);
    for (const missing of required) {
      grants.set(required.filter((grant) => grant !== missing));
      await harness.navigateByUrl(url);
      expect(router.url).toBe('/');
    }
    grants.set(required);
    await harness.navigateByUrl(url);
    expect(router.url).toBe(url);
  });
});
