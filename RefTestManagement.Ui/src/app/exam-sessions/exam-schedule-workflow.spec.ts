import { registerLocaleData } from '@angular/common';
import localeDe from '@angular/common/locales/de';
import localeFr from '@angular/common/locales/fr';
import localeNl from '@angular/common/locales/nl';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { ApolloLink } from '@apollo/client';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { provideApollo } from 'apollo-angular';
import { concat, firstValueFrom, NEVER, of, Subject } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type {
  AcceptPrivacyNoticeInput, GetPrivacyNoticeQuery, GetRefTestByTokenQuery, RescheduleExamSessionInput,
  StaffScheduleFragment, StartRefTestInput,
} from '../../../graphql/generated';
import de from '../../../public/i18n/de.json';
import en from '../../../public/i18n/en.json';
import fr from '../../../public/i18n/fr.json';
import nl from '../../../public/i18n/nl.json';
import { createAppApolloCache } from '../app.config';
import { routes } from '../app.routes';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';

const dictionaries = { en, nl, fr, de };
type Language = keyof typeof dictionaries;
const sessionId = '10000000-0000-0000-0000-000000000001';
const grant = Permissions.RefTests.RescheduleExamSession;
const issued = '2027-02-01T08:00:00Z';
const schedule: StaffScheduleFragment = {
  mode: 'AS_SOON_AS_ELIGIBLE', invitationAtUtc: null, timeZoneId: 'Europe/Brussels',
  opensAtUtc: '2027-02-11T08:00:00Z', startBeforeUtc: '2027-02-18T08:00:07Z',
  validitySeconds: 604807,
};

/** Reset the injector, router, history and Apollo cache between visits. Only the identity
 * and Apollo transport are simulated. The guest has no staff identity or permissions. */
async function open(url: string, link: ApolloLink, language: Language, staff?: 'creator' | 'organizer') {
  TestBed.resetTestingModule();
  const permissions = signal<string[]>(staff ? [...ExamSessionAccess.create] : []);
  if (staff === 'organizer') permissions.update(list => [...list, grant]);
  const state = { status: staff ? 'authenticated' : 'unauthenticated' };
  const cache = createAppApolloCache();
  TestBed.configureTestingModule({
    providers: [
      { provide: FeatureCapabilities, useValue: {
        has: () => true, status: signal('ready'), reportFormats: signal(['PDF', 'XLSX']), refresh: vi.fn().mockResolvedValue(undefined),
      } },
      provideRouter(routes),
      provideTranslateService(),
      provideApollo(() => ({ link, cache }), { useMutationLoading: true }),
      {
        provide: Auth,
        useValue: {
          authenticationState$: of(state), authenticationState: signal(state),
          isAuthenticated: signal(!!staff), user: signal(staff ? { sub: staff } : null),
        },
      },
      {
        provide: PermissionsService,
        useValue: { permissions, hasPermission: (key: string) => permissions().includes(key) },
      },
    ],
  });
  if (language !== 'en') {
    registerLocaleData({ nl: localeNl, fr: localeFr, de: localeDe }[language], language + '-BE');
  }
  const translate = TestBed.inject(TranslateService);
  translate.setTranslation(language, dictionaries[language]);
  await firstValueFrom(translate.use(language));
  const harness = await RouterTestingHarness.create(url);
  const settle = () => harness.fixture.whenStable();
  await settle();
  const root = harness.fixture.nativeElement as HTMLElement;
  const button = (key: string) => {
    // The submit control and its modal confirmation share the same translated label.
    const active = root.querySelector('[role=dialog]') ?? root;
    return [...active.querySelectorAll('button')].find(item => item.textContent.trim() === translate.instant(key));
  };
  async function click(key: string) {
    const target = button(key);
    expect(target?.disabled, key).toBe(false);
    target!.click();
    await settle();
  }
  return { root, permissions, button, click, settle, translate, router: TestBed.inject(Router) };
}

function sitting() {
  let current = {
    ...schedule, opensAtUtc: '2027-02-10T08:00:00Z', startBeforeUtc: '2027-02-17T08:00:07Z',
  };
  const changes: RescheduleExamSessionInput[] = [];
  const reads: boolean[] = [];
  const link = new ApolloLink(({ operationName, variables }) => {
    if (operationName === 'ExamSessionsInvalidated') return NEVER;
    if (operationName === 'RescheduleExamSession') {
      const input = variables['input'] as RescheduleExamSessionInput;
      changes.push(input);
      const previous = current;
      const applied = input.previewFingerprint === 'reviewed';
      if (applied) current = schedule;
      return of({ data: { rescheduleExamSession: { scheduleChangePayload: {
        previous, proposed: schedule, affectedCount: 21, excludedCount: 0, deliveredCount: 2,
        reopeningRequired: false, answerKeyExposed: false,
        previewFingerprint: 'reviewed', errorCode: null, isOverride: false, applied, refreshFailed: false,
      } } } });
    }
    if (operationName !== 'GetExamSession' || variables['id'] !== sessionId) {
      throw new Error('Unexpected staff operation');
    }
    const last = variables['after'] === 'page-two';
    const allowed = variables['includeScheduleAction'] === true;
    reads.push(allowed);
    const nodes = Array.from({ length: last ? 1 : 20 }, (_, i) => {
      const position = last ? 21 : i + 1;
      return {
        id: 'entry-' + position, position, submittedAtUtc: issued, version: null,
        excluded: false, status: 'PENDING', failure: null, retryExpiresAtUtc: null,
        retryBlockedUntilUtc: null, refTestId: 'attempt-' + position, invitationSent: position <= 2,
        isScheduleOverride: false, name: null, email: null, schedule: current,
      };
    });
    return of({ data: { examSession: {
      __typename: 'ExamSession', id: sessionId, name: 'Morning', title: 'Winter', createdAtUtc: issued,
      rosterLockedAtUtc: null, version: current === schedule ? 2 : 1, ...(allowed && { canReschedule: true }),
      settings: {
        scoringPolicy: {
          passingPercentage: 70, correct: 1, inCorrect: -1, notAnswered: 0, negativeScore: false,
          penalizeGuessingStrategy: true, origin: 'DEPLOYMENT', frozenAtUtc: issued, version: 1,
        },
        numberOfQuestions: 1, maxTimeInMinutes: 30, selection: 'SHARED_RANDOM',
        scheduledAt: current.opensAtUtc, schedule: current, sendAutomatedInvitations: true, sendAutomatedResults: false,
      },
      roster: {
        __typename: 'ExamSessionRosterConnection', totalCount: 21, nodes,
        pageInfo: { hasNextPage: !last, endCursor: last ? null : 'page-two' },
        summary: {
          confirmedCount: 21, rosterCount: 21, removedCount: 0, excludedCount: 0,
          uncreatedCount: 0, deliveredCount: 2, pendingApproval: 0, rejected: 0,
          pending: 21, inProgress: 0, completed: 0, expired: 0,
        },
      },
    } } });
  });
  return { link, changes, reads, get current() { return current; } };
}

async function review(browser: Awaited<ReturnType<typeof open>>) {
  const { root, click, settle, translate } = browser;
  await click('scheduleSession.change');
  async function setOpening(date: string, time: string) {
    const picker = root.querySelector<HTMLElement>('app-datetime-picker[data-field=opensAt]')!;
    for (const [selector, value] of [['app-datepicker', date], ['app-time-picker', time]]) {
      const input = picker.querySelector<HTMLInputElement>(selector + ' input')!;
      input.value = value;
      input.dispatchEvent(new Event('input'));
      input.dispatchEvent(new Event('blur'));
      await settle();
    }
  }
  await setOpening('28/03/2027', '02:30');
  await click('scheduleEdit.review');
  expect(root.textContent).toContain(translate.instant('examSchedule.errors.gap'));
  await setOpening('11/02/2027', '09:00');
  await click('scheduleEdit.review');
}

const original = '70000000-0000-4000-8000-000000000001';
const replacement = '70000000-0000-4000-8000-000000000002';

function notice(language: Language, revision: string, serverTimeUtc: string): GetPrivacyNoticeQuery {
  const locale = dictionaries[language];
  const version = revision === original ? 'v1' : 'v2';
  const section = (key: string, paragraphs: string[], linkLabel: string | null = null) =>
    ({ key, title: key, paragraphs, linkLabel });
  return { privacyNotice: {
    controllerName: 'Test controller', controllerAddress: 'Test address', contactEmail: 'notice@example.invalid',
    noticeVersion: version, noticeEffectiveDate: '2027-02-01', retentionYears: 3,
    revision, currentRevision: revision, superseded: false, format: 1,
    serverTimeUtc, refreshAtUtc: '2027-02-18T23:00:00Z',
    document: {
      language, title: locale.privacy.title, linkLabel: locale.ref_test.privacy_consent_link,
      consent: locale.ref_test.privacy_consent, updated: '01/02/2027 ' + version,
      sections: [
        section('controller', ['Assistance', 'Test controller, Test address, notice@example.invalid'], 'Contact'),
        section('data', ['Exam records']),
        section('participantGroups', ['Purpose', 'Lifetime', 'Corrections']),
        section('purposes', ['Purposes']),
        section('basis', ['Basis']),
        section('recipients', ['Recipients']),
        section('retention', ['3 years']),
        section('rights', ['Contact notice@example.invalid']),
        section('dataExport', ['Copy'], 'Request a copy'),
        section('consentWithdrawal', ['Withdrawal'], 'Request withdrawal'),
        section('cookies', ['Cookies'], 'Cookies'),
      ],
    },
  } };
}

/** Each synthetic invitation has its own attempt, lock stream and in-memory session credential.
 * The server clock can move independently of the browser clock. */
function participant(profile: 'a' | 'b', effectiveSchedule = () => schedule) {
  const invitation = profile.repeat(32);
  const credential = 'rts1.' + profile;
  const operations: string[] = [];
  const extension = new Subject<ApolloLink.Result>();
  const attempt = { now: issued, startedAt: null as string | null, minutes: 30, starts: 0, changeAtStart: false };
  const id = profile === 'a' ? 'attempt-1' : 'attempt-2';
  let revision = original;
  let receipt: string | undefined;
  let language: Language = 'en';
  function snapshot(): GetRefTestByTokenQuery['refTestByToken'] {
    const { now, startedAt, minutes } = attempt;
    const window = effectiveSchedule();
    return {
      __typename: 'ParticipantRefTest', id, name: id, email: '', numberOfQuestions: 1,
      maxTimeInMinutes: minutes, resultsSent: false, sendResultsAutomatically: false,
      scoreAvailability: 'UNAVAILABLE', reviewAvailability: 'UNAVAILABLE',
      status: startedAt ? 'IN_PROGRESS' : 'PENDING',
      availability: startedAt ? 'RUNNING' : now < window.opensAtUtc ? 'WAITING'
        : now < window.startBeforeUtc ? 'READY' : 'CLOSED',
      serverTimeUtc: now, opensAtUtc: window.opensAtUtc, startBeforeUtc: window.startBeforeUtc,
      timeZoneId: window.timeZoneId, startedAt, currentQuestionIndex: null, selectedAnswerIds: [],
      scoringOutcome: null, passingPercentage: null,
      questionScore: null, questionTotal: 1, answerScore: null, answerTotal: null, percentage: null,
      questions: startedAt ? [{
        id: 'question', number: null, phrase: { en: 'Exam question' },
        answers: [{ id: 'answer', number: null, phrase: { en: 'Answer' }, isCorrect: null }],
      }] : [],
    };
  }
  const link = new ApolloLink(({ operationName, variables }) => {
    operations.push(operationName ?? '');
    const input = variables['input'] as Partial<AcceptPrivacyNoticeInput & StartRefTestInput> | undefined;
    const token = input?.token ?? variables['token'];
    if (token && token !== invitation && token !== credential) throw new Error('Wrong profile');
    switch (operationName) {
      case 'GetRefTestByToken':
        return of({ data: { refTestByToken: {
          ...snapshot(), ...(variables['includeNotice'] === true && { noticeOfferRevision: revision === original ? '1' : '2' }),
        } } });
      case 'GetPrivacyNotice':
        language = variables['language'] as Language;
        return of({ data: notice(language, revision, attempt.now) });
      case 'AcceptPrivacyNotice':
        if (input?.expectedAttemptId !== id || input.noticeLanguage !== language ||
            input.noticeOfferRevision !== (revision === original ? '1' : '2') || input.noticeRevision !== revision ||
            input.noticeVersion !== (revision === original ? 'v1' : 'v2')) throw new Error('Wrong notice');
        receipt = revision === original ? '80000000-0000-4000-8000-000000000001' : '80000000-0000-4000-8000-000000000002';
        return of({ data: { acceptPrivacyNotice: { participantRefTest: { id, noticeReceiptId: receipt }, errors: [] } } });
      case 'CreateRefTestSession':
        if (token !== (revision === original ? invitation : credential)) throw new Error('Unexpected exchange credential');
        return of({ data: { createRefTestSession: { participantSessionDto: { sessionToken: credential }, errors: [] } } });
      case 'getResultsEmailDelayMinutes':
        return of({ data: { resultsEmailDelayMinutes: 0 } });
      case 'RefTestSessionLock':
        if (token !== credential) throw new Error('Expected a session credential');
        return concat(of({ data: { refTestSessionLock: { status: 'ACQUIRED' } } }), NEVER);
      case 'StartRefTest':
        if (token !== credential) throw new Error('Expected a session credential');
        if (!attempt.startedAt) {
          if (!receipt || input?.noticeReceiptId !== receipt) throw new Error('Expected the accepted notice receipt');
          if (attempt.changeAtStart) {
            attempt.changeAtStart = false;
            revision = replacement;
            receipt = undefined;
            return of({ data: { startRefTest: {
              participantRefTest: null, errors: [{ __typename: 'PrivacyNoticeChangedError' }],
            } } });
          }
          attempt.startedAt = attempt.now;
          attempt.starts++;
        }
        return of({ data: { startRefTest: { participantRefTest: snapshot(), errors: [] } } });
      case 'RefTestTimeExtended':
        return extension;
      case 'CompleteRefTest':
        return of({ data: { completeRefTest: { participantRefTest: {
          id, questionScore: 0, questionTotal: 1, answerScore: 0, answerTotal: 1,
          percentage: 0, scoringOutcome: 'FAILED', passingPercentage: 70,
          scoreAvailability: 'RELEASED', reviewAvailability: 'PENDING',
          sendResultsAutomatically: false, resultsSent: false,
        } } } });
      default:
        throw new Error('Unexpected participant operation');
    }
  });
  return {
    attempt, operations,
    visit: (language: Language = 'en') => open('/ref-test#' + invitation, link, language),
    extend(minutes: number) {
      attempt.minutes = minutes;
      extension.next({ data: { refTestTimeExtended: { id, newMaxTimeInMinutes: minutes } } });
    },
  };
}

describe('Exam scheduling through the application routes', () => {
  afterEach(() => {
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  it.each(['en', 'nl', 'fr', 'de'] as const)('reviews the whole sitting after loading more rows and keeps a delivered link in %s', async language => {
    vi.setSystemTime(new Date(issued));
    const server = sitting();
    const guest = participant('a', () => server.current);
    const original = await guest.visit(language);
    expect(original.root.querySelector('time')?.dateTime).toBe('2027-02-10T08:00:00Z');
    const browser = await open('/exam-sessions/' + sessionId, server.link, language, 'organizer');
    const { root, click, translate } = browser;
    const roster = translate.instant('examReview.roster', { count: 21 });
    const policy = root.querySelector('app-scoring-settings')!;
    expect(policy.querySelector('h2')?.textContent).toContain(translate.instant('scoring.title'));
    expect(policy.textContent).toContain(translate.instant('scoring.inherited'));
    expect(policy.textContent).toContain('70%');
    expect(policy.querySelector('input, select, button')).toBeNull();
    expect(root.querySelector('#roster')?.textContent.trim()).toBe(roster);
    await click('examDetail.loadMore');
    const rows = root.querySelectorAll('table[aria-labelledby=roster] tbody tr');
    expect(rows).toHaveLength(21);
    expect(rows[0].textContent).toContain(translate.instant('examDetail.row', { number: 1 }));
    expect(rows[20].textContent).toContain(translate.instant('examDetail.row', { number: 21 }));
    expect(browser.button('examDetail.loadMore')).toBeUndefined();
    expect(root.querySelector('#roster')?.textContent.trim()).toBe(roster);
    await review(browser);
    const input = {
      id: sessionId, expectedVersion: 1, schedule: {
        mode: schedule.mode, timeZoneId: schedule.timeZoneId, opensAt: '2027-02-11T09:00:00+01:00',
        validity: 'PT604807S',
      },
    };
    expect(server.changes).toEqual([input]);
    const notice = root.querySelector('#delivered-warning')!;
    expect(notice.textContent.trim()).toBe(dictionaries[language].scheduleEdit.warning);
    expect(document.activeElement).toBe(notice.closest('[role=status]'));
    expect(browser.button('common.save')?.getAttribute('aria-describedby')).toBe(notice.id);
    expect(root.textContent).toContain(translate.instant('scheduleEdit.counts', { affected: 21, excluded: 0, delivered: 2 }));
    await click('common.save');
    expect(server.changes).toEqual([input, { ...input, previewFingerprint: 'reviewed' }]);
    expect(root.querySelector('app-reschedule-dialog')).toBeNull();
    expect(server.reads.length).toBeGreaterThanOrEqual(4);
    expect(root.querySelectorAll('table[aria-labelledby=roster] tbody tr')).toHaveLength(21);
    const waiting = await guest.visit(language);
    expect(waiting.root.querySelector('#access-status')?.textContent.trim()).toBe(dictionaries[language].examAccess.WAITING);
    expect(waiting.root.textContent).toContain(dictionaries[language].examAccess.finish);
    expect([...waiting.root.querySelectorAll('time')].map(t => t.dateTime))
      .toEqual([schedule.opensAtUtc, schedule.startBeforeUtc]);
    expect(waiting.root.textContent).toContain('Europe/Brussels (UTC+01:00)');
    expect(guest.operations).toEqual(['GetRefTestByToken', 'GetRefTestByToken']);
  });

  it('requires a separate grant and drops the reviewed write on revocation', async () => {
    vi.setSystemTime(new Date(issued));
    const server = sitting();
    const url = '/exam-sessions/' + sessionId;
    const creator = await open(url, server.link, 'en', 'creator');
    expect(creator.root.querySelector('#schedule')).not.toBeNull();
    expect(creator.button('scheduleSession.change')).toBeUndefined();
    const organizer = await open(url, server.link, 'en', 'organizer');
    await review(organizer);
    expect(organizer.button('common.save')).toBeDefined();
    organizer.permissions.update(list => list.filter(p => p !== grant));
    await organizer.settle();
    expect(organizer.button('common.save')).toBeUndefined();
    expect(organizer.button('scheduleSession.change')).toBeUndefined();
    expect(server.reads).toEqual([false, true, false]);
    expect(server.changes).toHaveLength(1);
    expect(server.changes[0].previewFingerprint).toBeUndefined();
  });

  it('requires a new choice after a changed edition at first start and retries with the current credential', async () => {
    const guest = participant('a');
    guest.attempt.now = '2027-02-18T07:59:00Z';
    guest.attempt.changeAtStart = true;
    const browser = await guest.visit();
    const checkbox = () => browser.root.querySelector<HTMLInputElement>('input[type=checkbox]')!;
    const link = () => browser.root.querySelector('#exam-notice-link')?.getAttribute('href');
    expect(link()).toContain(original);
    checkbox().click();
    await browser.settle();
    await browser.click('ref_test.start_button');
    await vi.waitFor(() => expect(link()).toContain(replacement));
    expect(browser.router.url).toBe('/ref-test/welcome');
    expect(guest.attempt.starts).toBe(0);
    expect(checkbox().checked).toBe(false);
    expect(browser.button('ref_test.start_button')?.disabled).toBe(true);
    expect(browser.root.querySelector('#exam-notice-message')?.textContent).toContain(en.ref_test.notice_changed);
    expect(browser.root.querySelector('app-question-card, app-ref-test-header')).toBeNull();
    checkbox().click();
    await browser.settle();
    await browser.click('ref_test.start_button');
    await vi.waitFor(() => expect(browser.root.querySelector('app-question-card')).not.toBeNull());
    expect(browser.router.url).toBe('/ref-test/take');
    expect(guest.attempt.starts).toBe(1);
    for (const operation of ['AcceptPrivacyNotice', 'CreateRefTestSession', 'RefTestSessionLock', 'StartRefTest']) {
      expect(guest.operations.filter(op => op === operation)).toHaveLength(2);
    }
  });

  it('starts once with consent, resumes after cutoff with no answers and submits with extra time', async () => {
    vi.spyOn(performance, 'now').mockReturnValue(0);
    const first = participant('a');
    const early = await first.visit();
    expect(early.router.url).toBe('/ref-test/welcome');
    expect(early.root.querySelector('[data-availability=WAITING]')).not.toBeNull();
    expect(early.root.querySelector('app-question-card, app-ref-test-header, input[type=checkbox]')).toBeNull();
    expect(first.operations).toEqual(['GetRefTestByToken']);

    first.attempt.now = '2027-02-18T07:59:00Z';
    const ready = await first.visit();
    expect(ready.button('ref_test.start_button')?.disabled).toBe(true);
    ready.root.querySelector<HTMLInputElement>('input[type=checkbox]')!.click();
    await ready.settle();
    await ready.click('ref_test.start_button');
    // The Apollo lock subscription can deliver after the router has stabilized.
    await vi.waitFor(() => expect(ready.root.querySelector('app-question-card')?.textContent).toContain('Exam question'));
    expect(ready.router.url).toBe('/ref-test/take');
    expect(first.operations.filter(op => !op.startsWith('Get') && !op.startsWith('get'))).toEqual([
      'AcceptPrivacyNotice', 'CreateRefTestSession', 'RefTestSessionLock', 'StartRefTest', 'RefTestTimeExtended',
    ]);
    expect(ready.root.querySelector('app-ref-test-header')?.textContent).toContain('30:00');

    first.attempt.now = schedule.startBeforeUtc;
    const resumed = await first.visit();
    const clock = () => resumed.root.querySelector('app-ref-test-header')?.textContent;
    // The configured deadline is 67 seconds after this start, including its seconds component.
    await vi.waitFor(() => expect(clock()).toContain('28:53'));
    expect(resumed.router.url).toBe('/ref-test/take');
    first.extend(40);
    await vi.waitFor(() => expect(clock()).toContain('38:53'));
    expect(first.attempt.starts).toBe(1);
    expect(first.operations.filter(op => op === 'AcceptPrivacyNotice')).toHaveLength(1);
    expect(first.operations.filter(op => op === 'GetPrivacyNotice')).toHaveLength(2);
    await resumed.click('ref_test.submit');
    await resumed.click('ref_test.dialog.submit.confirm');
    await vi.waitFor(() => expect(resumed.root.querySelector('app-ref-test-results')).not.toBeNull());
    expect(resumed.root.querySelector('app-scoring-result')?.textContent).toContain('70%');
    expect(first.operations).not.toContain('GetScoreConfiguration');
    expect(first.operations.filter(op => op === 'CompleteRefTest')).toHaveLength(1);

    const second = participant('b');
    second.attempt.now = schedule.opensAtUtc;
    const other = await second.visit();
    expect(other.root.querySelector('[data-availability=READY]')).not.toBeNull();
    expect(other.root.textContent).toContain('attempt-2');
    expect(other.root.textContent).not.toContain('attempt-1');
    second.attempt.now = schedule.startBeforeUtc;
    await other.click('examAccess.check');
    expect(other.root.querySelector('[data-availability=CLOSED]')).not.toBeNull();
    expect(other.root.querySelector('app-question-card, app-ref-test-header, input[type=checkbox]')).toBeNull();
    expect(second.operations).toEqual(['GetRefTestByToken', 'GetPrivacyNotice', 'GetRefTestByToken']);
  });
});
