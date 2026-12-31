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
import { Banner } from '../services/banner';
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
  createdAtUtc: '2026-01-04T08:30:00Z',
  rosterLockedAtUtc: '2026-01-04T09:30:00Z',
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

  function pull(distance = 200): void {
    const heading = root.querySelector('app-pull-to-refresh h1')!;
    const touch = (type: string, clientY?: number) => {
      const event = new Event(type, { bubbles: true, cancelable: true });
      heading.dispatchEvent(Object.assign(event, { touches: clientY === undefined ? [] : [{ clientY }] }));
    };
    touch('touchstart', 50);
    touch('touchmove', 50 + distance);
    touch('touchend');
  }

  function button(label: string): HTMLButtonElement {
    const match = Array.from(root.querySelectorAll('button')).find(
      (element) => element.textContent?.trim() === label,
    );
    if (!match) throw new Error(`Missing button: ${label}`);
    return match;
  }

  it('distinguishes same-name sessions in both layouts and gates links independently', async () => {
    directory.mockResolvedValue(page([first, second]));
    await fixture.whenStable();

    expect(root.querySelector('a[href="/"]')).not.toBeNull();
    expect(root.querySelectorAll('table thead th[scope="col"]')).toHaveLength(4);
    expect(root.querySelector('table caption')?.textContent).toContain('examDirectory.title');
    expect(root.querySelector('a[href^="/exam-sessions"]')).toBeNull();
    for (const selector of ['ul[aria-label] > li', 'table tbody tr']) {
      const rows = root.querySelectorAll(selector);
      expect(rows).toHaveLength(2);
      for (const [index, session] of [first, second].entries()) {
        const row = rows[index];
        expect(row.textContent).toContain(session.name);
        expect(row.textContent).toContain(session.title);
        expect(row.textContent).toContain(session.id.slice(0, 8));
        expect(row.querySelector('time')?.dateTime).toBe(session.createdAtUtc);
        expect(row.textContent).toContain(index ? 'examDirectory.locked' : 'examDirectory.open');
      }
    }

    grants.update((current) => [...current, ref.ViewExamSession]);
    await fixture.whenStable();
    for (const layout of ['ul[aria-label]', 'table']) {
      const links = root.querySelectorAll(`${layout} a`);
      expect(links).toHaveLength(2);
      for (const [index, session] of [first, second].entries()) {
        expect(links[index].getAttribute('href')).toBe('/exam-sessions/' + session.id);
        expect(links[index].textContent).toContain(session.id.slice(0, 8));
      }
    }
    expect(root.querySelector('a[href="/exam-sessions/create"]')).toBeNull();

    grants.update((current) => [...current, ref.Create, ref.CreateExamSession]);
    await fixture.whenStable();
    expect(root.querySelectorAll('a[href="/exam-sessions/create"]')).toHaveLength(1);
  });

  it('uses the returned cursor, refetches previous pages and moves focus to the heading', async () => {
    directory.mockResolvedValueOnce(page([first], 'opaque+/=')).mockResolvedValueOnce(page([second]));
    await fixture.whenStable();
    expect(root.querySelectorAll('nav[aria-label="examDirectory.pages"]')).toHaveLength(1);
    expect(button('common.previous').disabled).toBe(true);
    button('common.next').click();
    await fixture.whenStable();
    expect(document.activeElement).toBe(root.querySelector('h1'));
    expect(root.textContent).toContain('20304050');
    expect(button('common.next').disabled).toBe(true);
    button('common.previous').click();
    await fixture.whenStable();
    expect(directory.mock.calls).toEqual([[null], ['opaque+/='], [null]]);
    expect(root.textContent).toContain('10203040');
    expect(root.querySelector('nav')).toBeNull();
  });

  it('reloads the current page once for a full pull and clears the shared indicator', async () => {
    directory.mockResolvedValueOnce(page([first], 'next')).mockResolvedValueOnce(page([second]));
    await fixture.whenStable();
    expect(root.textContent).not.toContain('examDirectory.refresh');
    button('common.next').click();
    await fixture.whenStable();

    pull(40);
    await fixture.whenStable();
    expect(directory).toHaveBeenCalledTimes(2);

    let finish!: (value: ReturnType<typeof page>) => void;
    directory.mockReturnValueOnce(new Promise((resolve) => (finish = resolve)));
    pull();
    TestBed.tick();
    expect(root.textContent).toContain('common.refreshing');
    expect(root.textContent).not.toContain('examDirectory.loading');
    expect(button('common.previous').disabled).toBe(true);
    pull();
    TestBed.tick();
    expect(directory.mock.calls).toEqual([[null], ['next'], ['next']]);

    finish(page([{ ...second, title: 'Updated' }]));
    await fixture.whenStable();
    expect(root.textContent).not.toContain('common.refreshing');
    expect(root.textContent).toContain('Updated');
    expect(button('common.previous').disabled).toBe(false);
  });

  it.each(['ul[aria-label]', 'table'])(
    'keeps the active %s link focused during a background refresh',
    async (layout) => {
      grants.update((current) => [...current, ref.ViewExamSession]);
      directory.mockResolvedValueOnce(page([first], 'next'));
      await fixture.whenStable();
      const link = root.querySelector<HTMLAnchorElement>(`${layout} a`)!;
      link.focus();

      let finish!: (value: ReturnType<typeof page>) => void;
      directory.mockReturnValueOnce(new Promise((resolve) => (finish = resolve)));
      invalidated.update((value) => value + 1);
      TestBed.tick();
      expect(root.querySelector('[role="status"]')?.textContent).toContain('examDirectory.loading');
      pull();
      TestBed.tick();
      expect(directory).toHaveBeenCalledTimes(2);
      expect(root.textContent).not.toContain('common.refreshing');
      expect(button('common.next').disabled).toBe(true);
      expect(document.activeElement).toBe(link);

      finish(page([{ ...first, title: 'Updated' }], 'next'));
      await fixture.whenStable();
      expect(root.querySelector(layout)?.textContent).toContain('Updated');
      expect(document.activeElement).toBe(link);
      expect(button('common.next').disabled).toBe(false);
    },
  );

  it('refreshes on invalidation and reconnect but ignores pulls while offline', async () => {
    grants.update((current) => [...current, ref.ViewExamSession, ref.Create, ref.CreateExamSession]);
    await fixture.whenStable();
    expect(root.querySelector('[role="status"] time')).not.toBeNull();
    invalidated.update((value) => value + 1);
    await fixture.whenStable();
    expect(directory).toHaveBeenCalledTimes(2);
    online.set(false);
    await fixture.whenStable();
    expect(root.textContent).toContain('examDirectory.offline');
    expect(root.textContent).not.toContain(first.name);
    expect(root.querySelector('a[href^="/exam-sessions"]')).toBeNull();
    pull();
    await fixture.whenStable();
    expect(directory).toHaveBeenCalledTimes(2);
    expect(root.textContent).not.toContain('common.refreshing');
    online.set(true);
    invalidated.update((value) => value + 1);
    await fixture.whenStable();
    expect(directory).toHaveBeenCalledTimes(3);
    expect(root.querySelector('a[href="/exam-sessions/create"]')).not.toBeNull();
  });

  it('removes both layouts and the pager when directory access is revoked during refresh', async () => {
    grants.update((current) => [...current, ref.ViewExamSession, ref.Create, ref.CreateExamSession]);
    directory.mockResolvedValueOnce(page([first], 'next'));
    await fixture.whenStable();
    let finish!: (value: ReturnType<typeof page>) => void;
    directory.mockReturnValueOnce(new Promise((resolve) => (finish = resolve)));
    pull();
    TestBed.tick();
    expect(root.textContent).toContain('common.refreshing');
    expect(root.querySelector('table')).not.toBeNull();
    expect(root.querySelector('ul[aria-label]')).not.toBeNull();

    grants.update((current) => current.filter((grant) => grant !== ref.ViewExamSessions));
    TestBed.tick();
    expect(root.textContent).not.toContain('common.refreshing');
    expect(root.querySelector('table, ul[aria-label], nav, a[href^="/exam-sessions"]')).toBeNull();
    expect(root.textContent).not.toContain(first.name);
    finish(page([second]));
    await fixture.whenStable();
    expect(root.textContent).not.toContain(second.id.slice(0, 8));
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('examDirectory.denied');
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
    expect(root.querySelector('table, ul[aria-label]')).toBeNull();
  });

  it('keeps global messages separate from local failures and clears revoked data', async () => {
    TestBed.inject(Banner).info('Global notice', '', 0);
    directory
      .mockResolvedValueOnce(page([]))
      .mockRejectedValueOnce(new Error('Unavailable'))
      .mockResolvedValueOnce(page())
      .mockRejectedValueOnce(new Error('EXAM_SESSION_DENIED'));
    await fixture.whenStable();
    expect(root.textContent).toContain('examDirectory.empty');
    expect(root.querySelector('table, ul[aria-label]')).toBeNull();

    pull();
    await fixture.whenStable();
    expect(root.textContent).not.toContain('common.refreshing');
    const retry = button('common.retry');
    expect(retry.closest('app-banner')).toBeNull();
    expect(retry.closest('[role="alert"]')?.textContent).toContain('examDirectory.failed');
    expect(root.querySelector('app-banner')?.textContent).toContain('Global notice');
    retry.click();
    await fixture.whenStable();
    expect(root.textContent).toContain(first.name);

    pull();
    await fixture.whenStable();
    expect(root.textContent).toContain('examDirectory.denied');
    pull();
    await fixture.whenStable();
    expect(directory).toHaveBeenCalledTimes(4);
    expect(root.textContent).not.toContain('common.refreshing');
    expect(root.textContent).not.toContain(first.name);
    expect(root.querySelector('table, ul[aria-label]')).toBeNull();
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
