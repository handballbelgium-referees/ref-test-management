import { HttpClient } from '@angular/common/http';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { ApolloLink } from '@apollo/client';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { provideApollo } from 'apollo-angular';
import { firstValueFrom, NEVER, of } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { CreateExamSessionInput, GetExamCreationDefaultsQuery, RetryExamSessionEntriesInput } from '../../../graphql/generated';
import { createAppApolloCache } from '../app.config';
import { routes } from '../app.routes';
import { Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';

const ref = Permissions.RefTests;
const morning = '10000000-0000-0000-0000-000000000001';
const evening = '20000000-0000-0000-0000-000000000002';
const entry = '30000000-0000-0000-0000-000000000003';
type CreationDefaults = GetExamCreationDefaultsQuery['examCreationDefaults'];
const defaults: CreationDefaults['scoring'] = {
  passingPercentage: 70, correct: 1, inCorrect: -1, notAnswered: 0,
  negativeScore: false, penalizeGuessingStrategy: true,
};
const publicationDefaults: CreationDefaults['publication'] = {
  score: 'IMMEDIATE', review: 'SESSION_CLOSE', revision: 1,
  scoreModes: ['IMMEDIATE', 'MANUAL', 'SESSION_CLOSE'], reviewModes: ['MANUAL', 'SESSION_CLOSE'],
};
const examCreationDefaults: CreationDefaults = {
  marker: 'reviewed-session', validitySeconds: 604807, scoring: defaults, publication: publicationDefaults,
};
const publication = {
  policy: {
    score: 'IMMEDIATE', review: 'SESSION_CLOSE', revision: 1,
    origin: 'DEFAULT', frozenAtUtc: '2026-01-03T08:30:00Z',
  },
  cycle: 1, closedAtUtc: null, nextCheckUtc: '2026-01-10T08:30:07Z', latestStartBeforeUtc: '2026-01-10T08:30:07Z',
  answerKeyExposed: false, runningCount: 1, completedCount: 0, scoresPublished: 0, reviewsPublished: 0,
  needsReviewCount: 0, closeBlock: 'AWAITING_START_DEADLINES',
};
const session = {
  __typename: 'ExamSession',
  id: morning,
  name: 'Morning',
  title: 'Winter',
  createdAtUtc: '2026-01-03T08:30:00Z',
  rosterLockedAtUtc: null,
  version: 1,
  settings: {
    scoringPolicy: { ...defaults, origin: 'DEPLOYMENT', version: 1, frozenAtUtc: '2026-01-03T08:30:00Z' },
    numberOfQuestions: 30,
    maxTimeInMinutes: 60,
    selection: 'SHARED_RANDOM',
    sendAutomatedInvitations: true,
    sendAutomatedResults: false,
    scheduledAt: null,
    schedule: {
      mode: 'AS_SOON_AS_ELIGIBLE', invitationAtUtc: null, timeZoneId: 'UTC',
      opensAtUtc: '2026-01-03T08:30:00Z', startBeforeUtc: '2026-01-10T08:30:07Z', validitySeconds: 604807,
    },
  },
};
const row = {
  __typename: 'ExamSessionRosterEntry',
  id: '40000000-0000-0000-0000-000000000004',
  position: 1,
  submittedAtUtc: session.createdAtUtc,
  excluded: false,
  version: null,
  status: 'PENDING',
  schedule: session.settings.schedule,
  isScheduleOverride: false,
  invitationSent: false,
  failure: null,
  retryExpiresAtUtc: null,
  retryBlockedUntilUtc: null,
  refTestId: 'ref-original',
  name: 'First Row',
  email: 'first@example.invalid',
};
const summary = {
  deliveredCount: 0,
  confirmedCount: 2, rosterCount: 2, excludedCount: 0, removedCount: 0, uncreatedCount: 1,
  pendingApproval: 0, rejected: 0, pending: 1, inProgress: 0, completed: 0, expired: 0,
};
const lastPage = { hasNextPage: false, endCursor: null };
const failedEmail = 'second@example.invalid';

type Transport = (operation: ApolloLink.Operation) => Record<string, unknown>;

/** Use real guards, routed screens, signal forms and generated Apollo operations. Only the
 * identity and transport are local substitutes. Each invocation gets a fresh client and cache. */
async function open(url: string, respond: Transport, extra: string[] = [], signIn?: { marker: string }) {
  const permissions = signal<string[]>([
    ref.ViewList, ref.ViewExamSession, ref.ViewExamSessions, ref.Create, ref.CreateExamSession,
    ref.AddExamSessionEntries, ref.RetryExamSessionEntries, ref.Approve, ...extra,
  ]);
  const cache = createAppApolloCache();
  const link = new ApolloLink((op) =>
    op.operationName === 'ExamSessionsInvalidated' ? NEVER : of({ data: respond(op) }),
  );
  TestBed.configureTestingModule({
    providers: [
      { provide: FeatureCapabilities, useValue: {
        has: () => true, status: signal('ready'), reportFormats: signal(['PDF', 'XLSX']), refresh: vi.fn().mockResolvedValue(undefined),
      } },
      provideRouter(routes),
      provideTranslateService({ fallbackLang: 'en' }),
      provideApollo(() => ({ link, cache }), { useMutationLoading: true }),
      signIn ? {
        provide: HttpClient,
        useValue: { get: (path: string) => {
          if (path === '/Account/Session') return of({ version: 1, marker: signIn.marker });
          if (path === '/Account/User') return of({ sub: 'staff', name: 'Staff', email: null, picture: null });
          if (path === '/Account/Permissions') return of(permissions());
          throw new Error('Unsupported account request');
        } },
      } : {
        provide: Auth,
        useValue: {
          authenticationState$: of({ status: 'authenticated' }),
          authenticationState: signal({ status: 'authenticated' }),
          isAuthenticated: signal(true),
          user: signal({ sub: 'staff' }),
        },
      },
      {
        provide: PermissionsService,
        useValue: { permissions, hasPermission: (key: string) => permissions().includes(key) },
      },
    ],
  });
  const translate = TestBed.inject(TranslateService);
  translate.setTranslation('en', {
    examDetail: {
      receipt: 'Saved {{accepted}}, failed {{failed}}',
      row: 'Row {{number}}',
      mean: 'Mean {{mean}} of {{count}}',
    },
  });
  await firstValueFrom(translate.use('en'));
  const harness = await RouterTestingHarness.create(url);
  const settle = () => harness.fixture.whenStable();
  await settle();
  const root = harness.fixture.nativeElement as HTMLElement;
  const button = (key: string) =>
    [...root.querySelectorAll('button')].find((item) => item.textContent.trim() === key);
  async function click(key: string) {
    const target = button(key);
    expect(target?.disabled, key).toBe(false);
    target!.click();
    await settle();
  }
  function type(input: HTMLInputElement, value: string) {
    input.value = value;
    input.dispatchEvent(new Event('input'));
  }
  return { root, cache, button, click, type, settle, permissions, router: TestBed.inject(Router) };
}

async function review(browser: Awaited<ReturnType<typeof open>>) {
  const { root, type, click } = browser;
  await click('ref_tests.create.form.users.add_participant');
  type(root.querySelector('#session-name')!, session.name);
  type(root.querySelector('#session-title')!, session.title);
  for (const [index, first] of ['First', 'Second'].entries()) {
    type(root.querySelector('#firstName-' + index)!, first);
    type(root.querySelector('#lastName-' + index)!, 'Row');
    type(root.querySelector('#email-' + index)!, index ? failedEmail : row.email);
  }
  const invitations = root.querySelector<HTMLSelectElement>('select[name=invitationMode]')!;
  invitations.value = 'AS_SOON_AS_ELIGIBLE';
  invitations.dispatchEvent(new Event('change'));
  await browser.settle();
  await click('examReview.heading');
  expect(root.querySelector('app-exam-session-review')).not.toBeNull();
}

describe('Exam session workflow', () => {
  afterEach(() => vi.useRealTimers());

  it('keeps a review across verification but rejects a new sign-in with the same account and grants', async () => {
    const signIn = { marker: 'A'.repeat(64) };
    const operations: string[] = [];
    const browser = await open('/exam-sessions/create', op => {
      operations.push(op.operationName ?? '');
      return { examCreationDefaults };
    }, [], signIn);
    await review(browser);
    const staff = TestBed.inject(Auth).session;
    expect(await staff.verify()).toBe(true);
    await browser.settle();
    expect(browser.button('examReview.confirm')).toBeDefined();
    signIn.marker = 'B'.repeat(64);
    expect(await staff.verify()).toBe(false);
    await browser.settle();
    expect(staff.phase()).toBe('retired');
    expect(browser.button('examReview.confirm')).toBeUndefined();
    expect(browser.root.querySelector('app-exam-session-review')).toBeNull();
    expect(operations).toEqual(['GetExamCreationDefaults']);
  });

  it('cancels the reviewed submission after reading only fresh defaults, without retaining a draft', async () => {
    const operations: string[] = [];
    const browser = await open('/exam-sessions/create', (op) => {
      operations.push(op.operationName ?? '');
      if (op.operationName === 'GetEnabledLanguages') return { enabledLanguages: ['en'] };
      return { examCreationDefaults };
    });
    await review(browser);
    await browser.click('common.cancel');
    expect(browser.router.url).toBe('/');
    // Returning home initializes its language summary when no root component has done so yet.
    expect(operations).toEqual(['GetExamCreationDefaults', 'GetEnabledLanguages']);
    expect(JSON.stringify(browser.cache.extract())).not.toContain(examCreationDefaults.marker);
    expect(JSON.stringify(browser.cache.extract()).includes(failedEmail)).toBe(false);
  });

  it('reviews and submits the latest draw, count, duration and invitation choice after editing', async () => {
    const submitted: CreateExamSessionInput[] = [];
    const browser = await open('/exam-sessions/create', ({ operationName, variables }) => {
      if (operationName === 'GetExamCreationDefaults') return { examCreationDefaults };
      if (operationName !== 'CreateExamSession') throw new Error('Unexpected request during review.');
      submitted.push(variables['input'] as CreateExamSessionInput);
      return { createExamSession: { examSessionReceipt: null } };
    });
    await review(browser);
    const { click, root, type } = browser;
    expect(root.querySelector('app-exam-session-review')?.textContent).toContain('examReview.SHARED_RANDOM');
    await click('examReview.back');
    type(root.querySelector('#numberOfQuestions')!, '23');
    type(root.querySelector('#maxTimeInMinutes')!, '38');
    root.querySelector<HTMLInputElement>('#randomQuestionsForEachUser')!.click();
    const invitations = root.querySelector<HTMLSelectElement>('select[name=invitationMode]')!;
    invitations.value = 'AT_OPENING';
    invitations.dispatchEvent(new Event('change'));
    await browser.settle();
    await click('examReview.heading');
    const settings = root.querySelector('app-exam-session-review dl')!;
    expect(settings.textContent).toContain('23 · examReview.RANDOM_PER_PARTICIPANT');
    expect(settings.textContent).toContain('38');
    expect(settings.textContent).toContain('examSchedule.AT_OPENING');
    expect(settings.textContent).not.toContain('examReview.fixedNumbers');
    expect(submitted).toHaveLength(0);
    await click('examReview.confirm');
    expect(submitted).toHaveLength(1);
    expect(submitted[0]).toMatchObject({
      numberOfQuestions: 23, maxTimeInMinutes: 38, selection: 'RANDOM_PER_PARTICIPANT',
      schedule: { mode: 'AT_OPENING' }, sendAutomatedInvitations: true,
    });
    expect(submitted[0].specificQuestionNumbers).toBeUndefined();
  });

  it('reopens a partial submission after first start and retries only the original failed row', async () => {
    vi.setSystemTime(new Date(session.createdAtUtc));
    let locked = false;
    const creates: CreateExamSessionInput[] = [];
    const retries: RetryExamSessionEntriesInput[] = [];
    let defaultsReads = 0;
    const respond: Transport = ({ operationName, variables }) => {
      if (operationName === 'GetExamCreationDefaults') {
        expect(variables['inSession']).toBe(true);
        defaultsReads++;
        return { examCreationDefaults };
      }
      if (operationName === 'CreateExamSession') {
        const input = variables['input'] as CreateExamSessionInput;
        creates.push(input);
        return { createExamSession: { examSessionReceipt: {
          __typename: 'ExamSessionReceipt',
          sessionId: morning, version: 1, accepted: 1, failed: 1, replayed: false,
          rows: input.rows.map((r, i) => ({
            rowKey: r.rowKey, entryId: i ? entry : row.id, failure: i ? 'INVITATION' : null,
          })),
        } } };
      }
      if (operationName === 'RetryExamSessionEntries') {
        retries.push(variables['input'] as RetryExamSessionEntriesInput);
        // The first retry commits, but the client never receives its receipt.
        if (retries.length === 1) return { retryExamSessionEntries: { examSessionReceipt: null } };
        return { retryExamSessionEntries: { examSessionReceipt: {
          __typename: 'ExamSessionReceipt',
          sessionId: morning, version: 3, accepted: 1, failed: 0, replayed: true,
          rows: [{ rowKey: creates[0].rows[1].rowKey, entryId: entry, failure: null }],
        } } };
      }
      if (operationName !== (locked ? 'GetExamSessionResults' : 'GetExamSession') || variables['id'] !== morning) {
        throw new Error('Unexpected request in the recovery workflow.');
      }
      if (locked) expect(variables['includePublication']).toBe(true);
      const recovered = retries.length > 0;
      const results = locked ? {
        percentage: null, scoringOutcome: null, passingPercentage: null,
        questionScore: null, answerScore: null, answerTotal: null,
      } : {};
      const second = { ...row, ...results, id: entry, position: 2 };
      return { examSession: {
        ...session,
        ...(locked && { publication }),
        version: recovered ? 3 : locked ? 2 : 1,
        rosterLockedAtUtc: locked ? '2026-01-03T09:00:00Z' : null,
        roster: {
          __typename: 'ExamSessionRosterConnection', totalCount: 2, pageInfo: lastPage,
          summary: { ...summary, inProgress: locked ? 1 : 0, uncreatedCount: recovered ? 0 : 1,
            ...(locked && { gradedCount: 0, meanPercentage: null, withdrawnCount: 0, anonymizedCount: 0 }),
            pending: locked && !recovered ? 0 : 1 },
          nodes: [
            { ...row, ...results, status: locked ? 'IN_PROGRESS' : 'PENDING' },
            recovered
              ? { ...second, name: 'Second Row', email: failedEmail, refTestId: 'ref-recovered' }
              : { ...second, status: null, failure: 'INVITATION', version: 1, schedule: null,
                  isScheduleOverride: null, invitationSent: null,
                  retryExpiresAtUtc: '2026-01-10T08:30:00Z', refTestId: null, name: null, email: null },
          ],
        },
      } };
    };

    const creator = await open('/exam-sessions/create', respond);
    await review(creator);
    expect(creates.length).toBe(0);
    await creator.click('examReview.confirm');
    expect(creates.length).toBe(1);
    expect(creates[0].sendAutomatedInvitations).toBe(true);
    expect(creates[0].expectedCreationMarker).toBe(examCreationDefaults.marker);
    expect(creates[0].expectedScoringDefaults).toEqual(defaults);
    expect(creates[0]).not.toHaveProperty('scoringOverride');
    expect(creates[0].expectedPublicationDefaults).toEqual({ score: 'IMMEDIATE', review: 'SESSION_CLOSE', revision: 1 });
    expect(creates[0]).not.toHaveProperty('publicationOverride');
    expect(creates[0].schedule).toMatchObject({ mode: 'AS_SOON_AS_ELIGIBLE', validity: 'PT604807S' });
    expect(creates[0]).not.toHaveProperty('scheduledAt');
    expect(creator.router.url).toBe('/exam-sessions/' + morning);
    expect(creator.root.textContent).toContain('Saved 1, failed 1');
    const receipt = creator.root.querySelector('section[role=status]')!;
    expect(receipt.textContent).toContain('examDetail.recover');
    expect(receipt.querySelector('li')?.textContent).toContain('Row 2');
    expect(creator.root.querySelectorAll('tbody tr')).toHaveLength(2);
    expect(creator.button('examDetail.add')).toBeDefined();
    for (const store of [creator.cache.extract(), localStorage, sessionStorage]) {
      expect(JSON.stringify(store).includes(failedEmail)).toBe(false);
    }

    // Drop the application injector, route state, in-memory receipt and GraphQL client.
    TestBed.resetTestingModule();
    locked = true;
    vi.setSystemTime(new Date('2026-01-04T08:30:00Z'));
    const reopened = await open('/exam-sessions/' + morning, respond, [ref.ViewDetail]);
    const { click, root, type } = reopened;
    expect(root.textContent).not.toContain('Saved 1');
    expect(root.textContent?.includes(failedEmail)).toBe(false);
    expect(root.textContent).toContain('examDetail.INVITATION');
    expect(root.textContent).toContain('examDetail.deadline');
    expect(reopened.button('examDetail.add')).toBeUndefined();
    expect(root.querySelector('header')?.textContent).toContain('examDirectory.locked');
    expect(root.querySelectorAll('header time')[1]?.getAttribute('datetime')).toBe('2026-01-03T09:00:00Z');
    expect(root.querySelector('tbody tr:last-child button')).toBe(reopened.button('examDetail.retry'));
    await click('examDetail.retry');
    const editor = root.querySelector('section[aria-labelledby=editor]')!;
    expect(editor.querySelector('time')?.dateTime).toBe(session.createdAtUtc);
    expect(editor.querySelector('legend')?.textContent).toContain('Row 2');
    expect(reopened.button('examDetail.more')).toBeUndefined();
    const inputs = root.querySelectorAll<HTMLInputElement>('fieldset input');
    expect(inputs).toHaveLength(3);
    expect([...inputs].every((field) => field.value === '')).toBe(true);
    ['Second', 'Row', failedEmail].forEach((value, i) => type(inputs[i], value));
    await reopened.settle();
    await click('examDetail.review');
    expect(editor.querySelector('ol li')?.textContent?.trim().startsWith('2.')).toBe(true);
    expect(editor.querySelector('time')?.dateTime).toBe(session.createdAtUtc);
    expect(editor.textContent).toContain('examReview.ready');
    expect(root.textContent).toContain('scheduleSession.inherit');
    expect(editor.querySelector('app-scoring-settings')?.textContent).toContain('scoring.inherited');
    expect(editor.querySelector('app-scoring-settings')?.textContent).toContain('70%');
    expect(editor.querySelector('app-publication-settings')?.textContent).toContain('publicationCreation.inherited');
    expect(editor.querySelector('app-publication-settings select')).toBeNull();
    expect(editor.textContent).toContain('09:30:00');
    expect(editor.textContent).toContain('Europe/Brussels (UTC+01:00)');
    expect(retries.length).toBe(0);
    await click('examDetail.confirm');
    expect(retries.length).toBe(1);
    expect(editor.querySelector('[role=alert]')?.textContent).toContain('examDetail.uncertain');
    expect(reopened.button('examReview.back')).toBeUndefined();
    expect(reopened.button('examDetail.confirm')).toBeUndefined();
    await click('common.retry');
    expect(retries).toHaveLength(2);
    expect(retries[1]).toEqual(retries[0]);
    expect(retries[0].sessionId).toBe(morning);
    expect(retries[0]).not.toHaveProperty('schedule');
    expect(retries[0]).not.toHaveProperty('scoringOverride');
    expect(retries[0]).not.toHaveProperty('expectedScoringDefaults');
    expect(retries[0]).not.toHaveProperty('publicationOverride');
    expect(retries[0]).not.toHaveProperty('expectedPublicationDefaults');
    expect(retries[0]).not.toHaveProperty('expectedCreationMarker');
    expect(defaultsReads).toBe(1);
    expect(retries[0].requestId).not.toBe(creates[0].requestId);
    expect(retries[0].rows.length).toBe(1);
    expect(retries[0].rows[0].entryId).toBe(entry);
    expect(retries[0].rows[0].expectedVersion).toBe(1);
    expect(retries[0].rows[0].email === failedEmail).toBe(true);
    expect(root.textContent).toContain('Saved 1, failed 0');
    expect(root.textContent).toContain('ref_tests.list.status.IN_PROGRESS');
    expect(root.textContent).toContain('ref_tests.list.status.PENDING');
    expect(reopened.button('examDetail.retry')).toBeUndefined();
    expect(creates.length).toBe(1);
  });

  it('keeps same-title rosters separate and removes the entire result projection on revocation', async () => {
    const later = {
      ...session, id: evening, name: 'Evening', createdAtUtc: '2026-01-03T18:00:00Z',
      settings: { ...session.settings, numberOfQuestions: 20, maxTimeInMinutes: 45 },
    };
    const queries: string[] = [];
    const cursors: unknown[] = [];
    const cursor = 'server-issued+/=';
    const browser = await open('/exam-sessions', ({ operationName, variables }) => {
      if (operationName === 'GetExamSessions') {
        return { examSessions: { nodes: [session, later], totalCount: 2, pageInfo: lastPage } };
      }
      queries.push(operationName ?? '');
      cursors.push(variables['after']);
      const showResults = operationName === 'GetExamSessionResults';
      const firstSession = variables['id'] === morning;
      const firstPage = firstSession && variables['after'] == null;
      const count = firstSession ? 21 : 1;
      const nodes = Array.from({ length: firstPage ? 20 : 1 }, (_, index) => {
        const position = firstPage ? index + 1 : count;
        const key = (firstSession ? 'morning-' : 'evening-') + position;
        return {
          ...row, position, id: 'entry-' + key, refTestId: 'attempt-' + key,
          submittedAtUtc: firstSession ? session.createdAtUtc : later.createdAtUtc,
          name: firstSession ? 'Early ' + position : 'Late', status: 'COMPLETED',
          ...(showResults && { scoringOutcome: position === 21 ? 'POLICY_UNKNOWN' : 'PASSED',
            passingPercentage: position === 21 ? null : 70, percentage: 75, questionScore: 15, answerScore: 30, answerTotal: 40 }),
        };
      });
      return { examSession: {
        ...(firstSession ? session : later),
        ...(variables['includePublication'] === true && { publication: null }),
        roster: {
          __typename: 'ExamSessionRosterConnection', totalCount: count, nodes,
          pageInfo: firstPage ? { hasNextPage: true, endCursor: cursor } : lastPage,
          summary: { ...summary, pending: 0, uncreatedCount: 0, completed: count,
            rosterCount: count, confirmedCount: count,
            ...(showResults && { gradedCount: count, meanPercentage: 75, withdrawnCount: 0, anonymizedCount: 0 }) },
        },
      } };
    }, [ref.ViewDetail]);
    const { root, settle, permissions, click, router } = browser;
    async function follow(path: string) {
      root.querySelector<HTMLAnchorElement>(`a[href="${path}"]`)!.click();
      await settle();
      expect(router.url).toBe(path);
    }

    await follow('/exam-sessions/' + morning);
    expect(root.textContent).toContain('Mean 75% of 21');
    expect(root.textContent).not.toContain('Early 21');
    expect(root.querySelectorAll('tbody tr')).toHaveLength(20);
    expect(root.querySelector('tbody app-scoring-result .text-success-700')).not.toBeNull();
    await click('examDetail.loadMore');
    expect(cursors).toEqual([null, cursor]);
    expect(root.textContent).toContain('Early 21');
    const rows = root.querySelectorAll('tbody tr');
    expect(rows).toHaveLength(21);
    expect(rows[0].querySelector('th')?.textContent).toContain('Row 1');
    expect(rows[0].querySelector('app-scoring-result .text-success-700')).not.toBeNull();
    expect(rows[20].querySelector('th')?.textContent).toContain('Row 21');
    expect(rows[20].textContent).toContain('30/40');
    expect(rows[20].querySelector('app-scoring-result .text-neutral-700')).not.toBeNull();
    expect(root.querySelector('tbody app-scoring-result details')).toBeNull();
    expect(browser.button('examDetail.loadMore')).toBeUndefined();
    expect(root.textContent).toContain('Mean 75% of 21');
    expect(root.querySelector('a[href^="/ref-tests/"]')).not.toBeNull();
    permissions.update((p) => p.filter((grant) => grant !== ref.ViewDetail));
    await settle();
    expect(root.textContent).not.toContain('75%');
    expect(root.querySelector('app-scoring-result')).toBeNull();
    expect(root.querySelector('#results')).toBeNull();
    expect(root.querySelectorAll('thead th')).toHaveLength(3);
    expect(root.querySelector('a[href^="/ref-tests/"]')).toBeNull();
    expect(queries.at(-1)).toBe('GetExamSession');
    expect(cursors.at(-1)).toBeNull();
    expect(root.querySelectorAll('tbody tr')).toHaveLength(20);
    expect(root.textContent).not.toContain('Early 21');
    await follow('/exam-sessions');
    await follow('/exam-sessions/' + evening);
    expect(root.textContent).toContain('Late');
    expect(root.textContent).not.toContain('Early');
    expect(root.querySelector('#settings')?.closest('section')?.textContent).toContain('45');
    expect(queries).toEqual(['GetExamSessionResults', 'GetExamSessionResults', 'GetExamSession', 'GetExamSession']);
    permissions.set([]);
    await settle();
    expect(root.textContent).toContain('examDetail.denied');
    expect(root.textContent).not.toContain('Late');
    expect(root.querySelector('table, #settings')).toBeNull();
    expect(JSON.stringify(browser.cache.extract())).not.toMatch(/percentage|gradedCount|meanPercentage/i);
  });
});
