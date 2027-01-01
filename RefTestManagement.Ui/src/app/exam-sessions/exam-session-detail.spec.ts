import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { ActivatedRoute, convertToParamMap, provideRouter, Router } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { firstValueFrom, of } from 'rxjs';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { RescheduleExamSessionGQL, RescheduleRefTestGQL } from '../../../graphql/generated';
import { Permissions } from '../auth/models/permissions';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';
import { ExamSessionData, SessionDetail, SessionResults } from './exam-session-data';
import { ExamSessionDetail } from './exam-session-detail';

const ref = Permissions.RefTests;
const id = '10000000-0000-0000-0000-000000000001';
const entry = '10000000-0000-0000-0000-000000000002';
const submitted = '2026-01-03T08:30:00Z';
const schedule = {
  mode: 'AT_OPENING' as const, timeZoneId: 'Europe/Brussels',
  opensAtUtc: '2099-01-03T08:30:00Z', startBeforeUtc: '2099-01-10T08:30:00Z',
  invitationAtUtc: '2099-01-03T08:30:00Z', validitySeconds: 604800,
};
const failed = {
  id: entry, position: 13, submittedAtUtc: submitted, version: 3, excluded: false,
  status: null, failure: 'BUILD' as const, retryExpiresAtUtc: '2099-01-10T08:30:00Z',
  retryBlockedUntilUtc: null, refTestId: null, name: null, email: null,
  schedule: null, invitationSent: null, isScheduleOverride: null,
  scoringOutcome: null, passingPercentage: null,
  percentage: null, questionScore: null, answerScore: null, answerTotal: null,
};
const session: SessionResults = {
  id, version: 5, name: 'Spring', title: 'Weekend', createdAtUtc: submitted, rosterLockedAtUtc: null,
  settings: {
    schedule,
    scoringPolicy: {
      passingPercentage: 70, correct: 1, inCorrect: -1, notAnswered: 0, negativeScore: false,
      penalizeGuessingStrategy: true, origin: 'OVERRIDE', frozenAtUtc: submitted, version: 1,
    },
    numberOfQuestions: 20, maxTimeInMinutes: 45, selection: 'SHARED_RANDOM',
    sendAutomatedInvitations: true, sendAutomatedResults: false, scheduledAt: null,
  },
  roster: {
    totalCount: 123,
    pageInfo: { hasNextPage: true, endCursor: 'opaque+/==' },
    summary: {
      deliveredCount: 62, confirmedCount: 123, rosterCount: 123, removedCount: 0, excludedCount: 1, uncreatedCount: 2,
      pendingApproval: 5, rejected: 3, pending: 10, inProgress: 12, completed: 86, expired: 4,
      withdrawnCount: 1, anonymizedCount: 0, gradedCount: 84, meanPercentage: 8300 / 84,
    },
    nodes: [
      { ...failed, id: 'completed', status: 'COMPLETED', name: 'Sample', refTestId: 'ref-id',
        schedule: { ...schedule, timeZoneId: 'UTC' }, invitationSent: true, isScheduleOverride: true,
        failure: null, scoringOutcome: 'FAILED', passingPercentage: 70, percentage: 0, questionScore: 0, answerScore: 0, answerTotal: 24 },
      failed,
    ],
  },
};
// The same session-wide summary accompanies every batch, including a retry on the second one.
function rosterBatch(after: string | null, version = session.version): SessionResults {
  const offset = after ? 20 : 0;
  const nodes = Array.from({ length: 20 }, (_, i) => {
    const position = offset + i + 1;
    if (position === 1) return { ...session.roster.nodes[0], position };
    if (position === 21) return { ...failed, position };
    return {
      ...session.roster.nodes[0], id: 'graded-' + position, position, name: 'Attempt ' + position,
      refTestId: 'ref-' + position, isScheduleOverride: false, percentage: 100,
      questionScore: 20, answerScore: 24, scoringOutcome: 'PASSED' as const,
    };
  });
  return {
    ...session, version,
    roster: {
      ...session.roster, nodes,
      pageInfo: { hasNextPage: true, endCursor: after ? 'batch-three' : 'opaque+/==' },
    },
  };
}

const receipt = { sessionId: id, version: 6, accepted: 1, failed: 0, replayed: false, rows: [] };

describe('ExamSessionDetail', () => {
  let fixture: ComponentFixture<ExamSessionDetail>;
  let root: HTMLElement;
  let viewport: EventTarget;
  let matchMedia: ReturnType<typeof vi.fn>;
  const online = signal(true);
  const invalidated = signal(0);
  const disabled = signal<string[]>([]);
  const permissions = signal<string[]>([]);
  const detail = vi.fn<(id: string, cursor: string | null) => Promise<SessionDetail | null>>();
  const add = vi.fn();
  const retry = vi.fn();
  const takeReceipt = vi.fn();
  const invalidateSchedules = vi.fn();
  const mutate = vi.fn();
  let retire: () => void;
  let suspend: () => void;
  let owner: AbortController;

  beforeEach(async () => {
    owner = new AbortController();
    permissions.set([ref.ViewExamSession, ref.ViewList, ref.ViewDetail, ref.Create,
      ref.AddExamSessionEntries, ref.RetryExamSessionEntries]);
    online.set(true);
    invalidated.set(0);
    disabled.set([]);
    detail.mockReset().mockResolvedValue(session);
    takeReceipt.mockReset().mockReturnValue(null);
    invalidateSchedules.mockReset();
    mutate.mockReset();
    add.mockReset().mockResolvedValue(receipt);
    retry.mockReset().mockResolvedValue(receipt);
    TestBed.configureTestingModule({
      imports: [ExamSessionDetail],
      providers: [
        provideRouter([]), provideTranslateService({ fallbackLang: 'en' }),
        { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ id })) } },
        { provide: PermissionsService, useValue: { hasPermission: (p: string) => permissions().includes(p) } },
        { provide: FeatureCapabilities, useValue: {
          has: (action: string) => !disabled().includes(action), status: signal('ready'),
        } },
        { provide: RescheduleExamSessionGQL, useValue: { mutate } },
        { provide: RescheduleRefTestGQL, useValue: { mutate } },
        { provide: ExamSessionData, useValue: { detail, takeReceipt, add, retry, invalidateSchedules,
          staff: {
            get lifetime() { return owner.signal; },
            locked: () => owner.signal.aborted,
            onSuspend: (callback: () => void) => {
              suspend = callback;
              return () => {};
            },
            onRetire: (callback: () => void) => {
              retire = callback;
              return () => {};
            },
          },
          online, invalidated, manualUpdates: signal(false), viewerKey: signal('staff') } },
      ],
    });
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('en', { scheduleSession: { delivered: 'Delivered {{count}}' }, examDetail: {
      mean: 'Mean {{mean}} of {{count}}', row: 'Row {{number}}',
      receipt: 'Saved {{accepted}}, failed {{failed}}',
    } });
    await firstValueFrom(translate.use('en'));
    viewport = Object.assign(new EventTarget(), { matches: false });
    matchMedia = vi.fn(() => viewport);
    vi.stubGlobal('matchMedia', matchMedia);
    try {
      fixture = TestBed.createComponent(ExamSessionDetail);
    } finally {
      vi.unstubAllGlobals();
    }
    root = fixture.nativeElement;
  });

  function button(key: string) {
    return Array.from(root.querySelectorAll('button')).find(b => b.textContent.trim() === key);
  }

  async function click(key: string) {
    expect(button(key), key).toBeDefined();
    button(key)!.click();
    await fixture.whenStable();
  }

  function enterRow(index: number, values: string[]) {
    const inputs = root.querySelectorAll('fieldset')[index].querySelectorAll('input');
    expect(inputs).toHaveLength(3);
    values.forEach((value, i) => {
      inputs[i].value = value;
      inputs[i].dispatchEvent(new Event('input'));
    });
  }

  async function fill() {
    enterRow(0, ['Test', 'Row', 'row@example.invalid']);
    await fixture.whenStable();
    await click('examDetail.review');
  }

  it('keeps additions independent of new sessions and permits failed-entry recovery with both off', async () => {
    disabled.set(['CreateSessions']);
    await fixture.whenStable();
    expect(button('examDetail.add')).toBeDefined();
    disabled.set(['CreateSessions', 'AddSessionEntries']);
    await fixture.whenStable();
    expect(button('examDetail.add')).toBeUndefined();
    await click('examDetail.retry');
    await fill();
    await click('examDetail.confirm');
    expect(retry).toHaveBeenCalledOnce();
    expect(add).not.toHaveBeenCalled();
  });

  it('retains a reviewed roster during a pause and requires explicit confirmation on resume', async () => {
    await fixture.whenStable();
    await click('examDetail.add');
    await fill();
    disabled.set(['AddSessionEntries']);
    await fixture.whenStable();
    expect(button('examDetail.confirm')?.disabled).toBe(true);
    expect(root.textContent).toContain('examDetail.featureDisabled');
    expect(root.textContent).toContain('row@example.invalid');
    disabled.set([]);
    await fixture.whenStable();
    expect(add).not.toHaveBeenCalled();
    await click('examDetail.confirm');
    expect(add).toHaveBeenCalledOnce();
  });

  it('keeps the mounted review through an interrupted background reload and reconciles once', async () => {
    await fixture.whenStable();
    await click('examDetail.add');
    await fill();
    const form = root.querySelector('#editor');
    let reject!: () => void;
    detail.mockReturnValueOnce(new Promise((_, fail) => { reject = () => fail(new Error('interrupted')); }));
    invalidated.update(event => event + 1);
    TestBed.tick();
    expect(detail).toHaveBeenCalledTimes(2);
    suspend();
    owner.abort();
    online.set(false);
    reject();
    await fixture.whenStable();
    expect(root.querySelector('#editor')).toBe(form);
    owner = new AbortController();
    online.set(true);
    invalidated.update(event => event + 1);
    await fixture.whenStable();
    expect(detail).toHaveBeenCalledTimes(3);
    expect(root.textContent).toContain('row@example.invalid');
    expect(add).not.toHaveBeenCalled();
  });

  it.each(['FEATURE_DISABLED', 'SETTINGS_UNAVAILABLE'])('preserves editable additions after a definite %s', async code => {
    add.mockRejectedValueOnce(new Error(code));
    await fixture.whenStable();
    await click('examDetail.add');
    await fill();
    await click('examDetail.confirm');
    expect(root.textContent).not.toContain('examDetail.uncertain');
    expect(root.textContent).toContain(code === 'FEATURE_DISABLED' ? 'examDetail.featureDisabled' : 'examDetail.settingsUnavailable');
    expect(root.querySelectorAll('fieldset input')[2]).toHaveProperty('value', 'row@example.invalid');
    expect(button('examDetail.review')?.disabled).toBe(false);
    expect(add).toHaveBeenCalledOnce();
  });

  it('closes the session dialog on session-window loss even if individual moves remain available', async () => {
    permissions.update(p => [...p, ref.RescheduleExamSession, ref.Reschedule]);
    detail.mockResolvedValue({ ...session, canReschedule: true });
    disabled.set(['MoveAttemptWindow']);
    await fixture.whenStable();
    await click('scheduleSession.change');
    disabled.set(['MoveSessionWindow']);
    await fixture.whenStable();
    expect(root.querySelector('[role=dialog]')).toBeNull();
    expect(button('scheduleSession.change')).toBeUndefined();
    expect(root.textContent).toContain('examDetail.scheduleUnavailable');
    expect(mutate).not.toHaveBeenCalled();
  });

  it.each(['examDetail.add', 'examDetail.retry'])('shows inherited rules through %s even with override access', async action => {
    permissions.update(list => [...list, ref.ConfigureScoring]);
    await fixture.whenStable();
    const rules = () => root.querySelector('app-scoring-settings')!;
    const disclosure = rules().closest('details')!;
    expect(disclosure.open).toBe(false);
    disclosure.querySelector('summary')!.click();
    expect(disclosure.open).toBe(true);
    expect(rules().textContent).toContain('scoring.override');
    expect(rules().textContent).toContain('70%');
    await click(action);
    expect(rules().closest('section')?.getAttribute('aria-labelledby')).toBe('editor');
    await fill();
    expect(rules().textContent).toContain('scoring.inherited');
    expect(rules().textContent).toContain('70%');
    expect(rules().querySelector('button, input, select')).toBeNull();
    await click('examDetail.confirm');
    const [submission] = (action === 'examDetail.add' ? add : retry).mock.calls[0];
    expect(submission).not.toHaveProperty('expectedScoringDefaults');
    expect(submission).not.toHaveProperty('scoringOverride');
  });

  it('labels adopted rules prospectively and blocks a new confirmation after a partial refresh', async () => {
    const adopted = { ...session.settings.scoringPolicy!, origin: 'UPGRADE' as const };
    detail.mockResolvedValue({ ...session, settings: { ...session.settings, scoringPolicy: adopted } });
    await fixture.whenStable();
    expect(root.textContent).toContain('scoring.upgrade');
    await click('examDetail.retry');
    await fill();
    expect(button('examDetail.confirm')).toBeDefined();
    detail.mockResolvedValue({ ...session, settings: { ...session.settings, scoringPolicy: null } });
    await click('examDirectory.refresh');
    expect(root.textContent).toContain('scoring.unavailable');
    expect(button('examDetail.confirm')).toBeUndefined();
    expect(button('examDetail.review')?.disabled).toBe(true);
    await click('common.cancel');
    expect(button('examDetail.retry')?.disabled).toBe(true);
    expect(button('examDetail.add')?.disabled).toBe(true);
    expect(retry).not.toHaveBeenCalled();
  });

  it.each([
    ['REFTEST_SCORING_STALE', 'scoring.stale'],
    ['REFTEST_SCORING_FORBIDDEN', 'scoring.forbidden'],
    ['REFTEST_SCORING_INVALID', 'scoring.invalid'],
  ])('announces %s and keeps the roster editable without blind retries', async (code, key) => {
    add.mockRejectedValueOnce(new Error(code));
    await fixture.whenStable();
    await click('examDetail.add');
    await fill();
    await click('examDetail.confirm');
    expect(root.querySelector('[role=alert]')?.textContent).toContain(key);
    expect(button('common.retry')).toBeUndefined();
    expect(root.querySelector<HTMLInputElement>('input[type=email]')?.value).toBe('row@example.invalid');
    expect(add).toHaveBeenCalledOnce();
  });

  it('uses the full summary, recorded zero and server cursor, never the default question denominator', async () => {
    detail.mockImplementation(async (_, after) => rosterBatch(after));
    await fixture.whenStable();
    expect(root.textContent).toContain('Delivered 62');
    expect(root.textContent).toContain('Europe/Brussels (UTC+01:00)');
    expect(root.textContent).toContain('scheduleSession.sent');
    expect(root.textContent).toContain('scheduleSession.override');
    const override = root.querySelector('tbody app-schedule-summary')!;
    expect(override.textContent).toContain('09:30:00');
    expect(override.textContent).toContain('Europe/Brussels (UTC+01:00)');
    expect(button('scheduleSession.change')).toBeUndefined();
    expect(root.querySelector('dl')?.textContent).toContain('86');
    expect(root.querySelector('header h1')?.textContent).toContain(session.name);
    expect(root.querySelector('header time')?.getAttribute('datetime')).toBe(submitted);
    expect(root.querySelector('header')?.textContent).toContain('examDirectory.open');
    expect(root.querySelector('a[href="/"]')?.textContent).toContain('ref_tests.create.back');
    expect(root.querySelector('#settings')?.textContent).toContain('examDetail.settings');
    expect(button('examDetail.loadMore')?.disabled).toBe(false);
    expect(root.textContent).toContain('Mean 98.81% of 84');
    expect(root.textContent).toContain('0%');
    expect(root.textContent).toContain('0/24');
    expect(root.textContent).not.toContain('0/20');
    expect(root.querySelector('a[href="/ref-tests/ref-id"]')).not.toBeNull();
    await click('examDetail.loadMore');
    expect(detail).toHaveBeenLastCalledWith(id, 'opaque+/==');
    const rows = root.querySelectorAll('tbody tr');
    expect(rows).toHaveLength(40);
    expect(rows[0].textContent).toContain('0/24');
    expect(rows[0].querySelector('app-scoring-result .text-error-700')?.textContent).toContain('0%');
    expect(rows[20].querySelector('button')).toBe(button('examDetail.retry'));
    expect(rows[21].textContent).toContain('24/24');
    expect(rows[21].querySelector('app-scoring-result .text-success-700')?.textContent).toContain('100%');
    expect(root.textContent).toContain('Mean 98.81% of 84');
    expect(document.activeElement).toBe(root.querySelector('app-session-paging [role=status]'));

    await click('examDetail.retry');
    invalidated.update(n => n + 1);
    await fixture.whenStable();
    expect(detail.mock.calls.slice(-2)).toEqual([[id, null], [id, 'opaque+/==']]);
    expect(root.querySelector('legend')?.textContent).toContain('Row 21');
    expect(button('examDetail.loadMore')?.disabled).toBe(true);
    await fill();
    await click('examDetail.confirm');
    expect(retry.mock.calls[0][0].rows[0]).toMatchObject({ entryId: entry, expectedVersion: 3 });
  });

  it('restarts from the first cursor instead of mixing session versions', async () => {
    detail.mockResolvedValueOnce(rosterBatch(null, 5))
      .mockResolvedValueOnce(rosterBatch('opaque+/==', 6))
      .mockResolvedValueOnce({ ...rosterBatch(null, 6), name: 'Updated session' })
      .mockResolvedValueOnce({ ...rosterBatch('opaque+/==', 6), name: 'Updated session' });
    await fixture.whenStable();
    await click('examDetail.loadMore');
    expect(detail.mock.calls.map(([, after]) => after)).toEqual([null, 'opaque+/==', null, 'opaque+/==']);
    expect(root.querySelectorAll('tbody tr')).toHaveLength(40);
    expect(root.querySelector('h1')?.textContent).toContain('Updated session');
    expect(root.textContent).toContain('examDetail.changed');
  });

  it('re-reads earlier rows when a withdrawal changes only the exclusion count', async () => {
    const first = rosterBatch(null);
    const second = rosterBatch('opaque+/==');
    const summary = { ...session.roster.summary, excludedCount: 2, withdrawnCount: 2 };
    first.roster.summary = second.roster.summary = summary;
    first.roster.nodes[0] = { ...failed, id: 'completed', position: 1, excluded: true, failure: null };
    detail.mockResolvedValueOnce(rosterBatch(null)).mockResolvedValueOnce(second)
      .mockResolvedValueOnce(first).mockResolvedValueOnce(second);
    await fixture.whenStable();
    expect(root.textContent).toContain('Sample');
    await click('examDetail.loadMore');
    expect(detail.mock.calls.map(([, after]) => after)).toEqual([null, 'opaque+/==', null, 'opaque+/==']);
    expect(root.querySelectorAll('tbody tr')).toHaveLength(40);
    expect(root.textContent).not.toContain('Sample');
    expect(root.querySelector('a[href="/ref-tests/ref-id"]')).toBeNull();
  });

  it('keeps the roster on a failed append and clears all results when a retry is denied', async () => {
    detail.mockResolvedValueOnce(rosterBatch(null))
      .mockRejectedValueOnce(new Error('EXAM_SESSION_RETRYABLE'))
      .mockRejectedValueOnce(new Error('EXAM_SESSION_DENIED'));
    await fixture.whenStable();
    await click('examDetail.loadMore');
    expect(root.querySelectorAll('tbody tr')).toHaveLength(20);
    expect(root.textContent).toContain('0/24');
    await click('common.retry');
    expect(detail.mock.calls).toEqual([[id, null], [id, 'opaque+/=='], [id, 'opaque+/==']]);
    expect(root.textContent).toContain('examDetail.denied');
    expect(root.querySelector('table, #results')).toBeNull();
  });

  async function resize(matches: boolean) {
    viewport.dispatchEvent(Object.assign(new Event('change'), { matches }));
    await fixture.whenStable();
  }

  it('uses the shared rows and cards with one retry target and restores focus after resizing', async () => {
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await fixture.whenStable();
    const rows = root.querySelectorAll<HTMLElement>('app-ref-test-table tr[app-ref-test-table-row]');
    expect(rows).toHaveLength(2);
    expect(root.querySelector('thead button, tbody input, app-ref-test-mobile-list')).toBeNull();
    rows[0].click();
    expect(navigate).toHaveBeenCalledWith(['/ref-tests', 'ref-id']);
    navigate.mockClear();
    rows[1].click();
    expect(matchMedia).toHaveBeenCalledWith('(width < 768px)');
    rows[0].querySelector('a')!.focus();

    await resize(true);
    expect(root.querySelector('app-ref-test-table')).toBeNull();
    const cards = root.querySelectorAll<HTMLElement>('app-ref-test-mobile-list app-ref-test-mobile-card');
    expect(cards).toHaveLength(2);
    expect(document.activeElement).toBe(cards[0].querySelector('a'));
    expect(cards[0].querySelector('a')?.getAttribute('href')).toBe('/ref-tests/ref-id');
    expect(cards[0].querySelector('app-schedule-summary')).not.toBeNull();
    expect(cards[0].textContent).toContain('scheduleSession.sent');
    expect(cards[0].querySelector('app-scoring-result .text-error-700')?.textContent).toContain('0%');
    expect(cards[1].querySelector('a, input, app-scoring-result')).toBeNull();
    expect(cards[1].querySelector('time')?.dateTime).toBe(submitted);
    expect(root.querySelectorAll('app-ref-test-mobile-list button')).toHaveLength(1);
    const trigger = button('examDetail.retry')!;
    for (const id of trigger.getAttribute('aria-describedby')!.split(' ')) {
      expect(cards[1].querySelectorAll('[id="' + id + '"]')).toHaveLength(1);
    }
    await click('examDetail.retry');
    expect(navigate).not.toHaveBeenCalled();
    await resize(false);
    await click('common.cancel');
    expect(document.activeElement).toBe(button('examDetail.retry'));
    expect(detail).toHaveBeenCalledTimes(1);
  });

  it('keeps mobile failures and exclusions inert and drops mobile grades on grant loss', async () => {
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const completed = session.roster.nodes[0];
    const nodes = [
      { ...completed, excluded: true },
      { ...failed, retryBlockedUntilUtc: '2099-01-05T00:00:00Z' },
      { ...failed, id: 'expired', retryExpiresAtUtc: '2021-01-05T00:00:00Z' },
      { ...completed, id: 'other' },
    ];
    detail.mockResolvedValue({ ...session, roster: { ...session.roster, nodes } });
    await resize(true);
    const cards = root.querySelectorAll<HTMLElement>('app-ref-test-mobile-card');
    expect(cards[0].textContent).toContain('examDetail.excluded');
    expect(cards[0].textContent).not.toContain('Sample');
    expect(cards[0].querySelector('a, button, app-scoring-result, app-schedule-summary')).toBeNull();
    expect(cards[1].textContent).toContain('examDetail.blocked');
    expect(cards[2].textContent).toContain('examDetail.expired');
    expect(button('examDetail.retry')).toBeUndefined();
    cards[0].click();
    cards[1].click();
    expect(navigate).not.toHaveBeenCalled();
    cards[3].click();
    expect(navigate).toHaveBeenCalledWith(['/ref-tests', 'ref-id']);
    expect(cards[3].textContent).toContain('0/24');

    permissions.set([ref.ViewExamSession, ref.ViewList]);
    await fixture.whenStable();
    expect(root.querySelector('app-ref-test-mobile-list :is(a, app-scoring-result)')).toBeNull();
    expect(root.textContent).not.toContain('0/24');
    root.querySelectorAll<HTMLElement>('app-ref-test-mobile-card')[3].click();
    expect(navigate).toHaveBeenCalledTimes(1);
  });

  it('keeps ungraded, failed and excluded entries in order without moving scores between rows', async () => {
    const completed = session.roster.nodes[0];
    const nodes = [
      { ...completed, id: 'ungraded', position: 11, scoringOutcome: 'UNGRADED', passingPercentage: null, percentage: null, questionScore: null, answerScore: null },
      failed,
      { ...completed, id: 'excluded', position: 14, excluded: true, name: null, refTestId: null },
      { ...completed, position: 15 },
      { ...completed, id: 'graded', position: 16, scoringOutcome: 'PASSED', passingPercentage: 75, percentage: 75, questionScore: 15, answerScore: 18 },
    ];
    detail.mockResolvedValue({ ...session, roster: { ...session.roster, nodes } });
    await fixture.whenStable();

    const table = root.querySelector<HTMLTableElement>('table[aria-labelledby="roster"]')!;
    expect(Array.from(table.querySelectorAll('th[scope=col]'), th => th.textContent?.trim())).toEqual([
      'ref_tests.list.table.participant', 'examDetail.submission',
      'ref_tests.list.table.status', 'ref_tests.list.table.results',
    ]);
    const rows = table.tBodies[0].rows;
    expect(rows).toHaveLength(nodes.length);
    nodes.forEach((node, i) => {
      expect(rows[i].querySelector('th[scope=row]')?.textContent).toContain('Row ' + node.position);
      expect(rows[i].querySelector('time')?.dateTime).toBe(submitted);
    });
    expect(rows[0].cells[3].textContent).toContain('examDetail.notGraded');
    expect(rows[1].cells[2].textContent).toContain('examDetail.BUILD');
    expect(rows[1].querySelector('button')).toBe(button('examDetail.retry'));
    expect(rows[2].cells[2].textContent).toContain('examDetail.excluded');
    expect(rows[2].textContent).not.toContain('0%');
    expect(rows[3].cells[3].textContent).toContain('0%');
    expect(rows[3].cells[3].textContent).toContain('0/24');
    expect(rows[4].cells[3].textContent).toContain('75%');
    expect(rows[3].cells[3].querySelector('.text-error-700')).not.toBeNull();
    expect(rows[4].cells[3].querySelector('.text-success-700')).not.toBeNull();
    expect(rows[4].cells[3].textContent).toContain('ref_test.results.question_score_short: 15');
    expect(table.querySelector('app-scoring-result :is(details, summary, button, svg)')).toBeNull();
    expect(rows[4].cells[3].textContent).toContain('18/24');
    expect(root.querySelectorAll('tbody button')).toHaveLength(1);
  });

  it('keeps historical and signed results independent of a session’s adopted rules', async () => {
    const row = session.roster.nodes[0];
    const nodes = [
      { ...row, percentage: 75, scoringOutcome: 'POLICY_UNKNOWN', passingPercentage: null },
      { ...row, id: 'later', position: 2, percentage: -12.5, scoringOutcome: 'FAILED',
        passingPercentage: 0, answerScore: -3 },
    ];
    detail.mockResolvedValue({ ...session, roster: { ...session.roster, nodes } });
    await fixture.whenStable();
    const [legacy, signed] = root.querySelectorAll('tbody app-scoring-result');
    expect(legacy.querySelector('.text-neutral-700')?.textContent).toContain('75%');
    expect(legacy.querySelector('.sr-only')?.textContent).toContain('scoring.unknownShort');
    expect(legacy.textContent).not.toContain('70%');
    expect(signed.textContent).toContain('-12.5%');
    expect(signed.querySelector('.text-error-700')).not.toBeNull();
    expect(signed.textContent).not.toMatch(/0%|scoring\.passMark/);
    expect(signed.textContent).toContain('-3/24');
  });

  it('allows questions-only results without attempt links and removes all score cells on revocation', async () => {
    permissions.set([ref.ViewExamSession, ref.ViewList, ref.ViewExamSessions, ref.ViewDetailQuestions]);
    await fixture.whenStable();
    expect(root.querySelector('a[href="/exam-sessions"]')?.textContent).toContain('examDetail.backToSessions');
    expect(root.querySelector('section[aria-labelledby=results]')?.textContent).toContain('Mean 98.81% of 84');
    expect(root.querySelector('tbody')?.textContent).toContain('0/24');
    expect(root.querySelector('tbody a, tbody button')).toBeNull();

    permissions.set([ref.ViewExamSession, ref.ViewList]);
    await fixture.whenStable();
    expect(root.querySelector('#results')).toBeNull();
    expect(root.querySelectorAll('th[scope=col]')).toHaveLength(3);
    for (const row of root.querySelectorAll<HTMLTableRowElement>('tbody tr')) {
      expect(row.cells).toHaveLength(3);
    }
    expect(root.querySelector('table')?.textContent).not.toContain('0/24');
    expect(root.querySelector('table')?.textContent).toContain('Sample');
  });

  it('keeps a partial receipt through a failed reload and clears it when access is denied', async () => {
    takeReceipt.mockReturnValue({
      ...receipt, failed: 1, rows: [
        { entryId: 'accepted', rowKey: 'one', failure: null },
        { entryId: entry, rowKey: 'two', failure: 'BUILD' },
      ],
    });
    detail.mockRejectedValueOnce(new Error('EXAM_SESSION_RETRYABLE'));
    await fixture.whenStable();
    expect(root.querySelector('[role=alert]')?.textContent).toContain('examDetail.failed');
    const saved = root.querySelector('section[role=status]')!;
    expect(saved.textContent).toContain('examDetail.recover');
    expect(saved.querySelector('li')?.textContent).toContain('Row 2');
    detail.mockRejectedValueOnce(new Error('EXAM_SESSION_DENIED'));
    await click('examDirectory.refresh');
    expect(root.querySelector('section[role=status]')).toBeNull();
    expect(root.textContent).toContain('examDetail.denied');
  });

  it('requires both the session grant and eligibility, then closes the review on a lock or access loss', async () => {
    permissions.update(p => [...p, ref.RescheduleExamSession]);
    await fixture.whenStable();
    expect(button('scheduleSession.change')).toBeUndefined();
    detail.mockResolvedValue({ ...session, canReschedule: true });
    await click('examDirectory.refresh');
    await click('scheduleSession.change');
    expect(root.querySelector('[role=dialog]')).not.toBeNull();
    permissions.set([ref.ViewExamSession, ref.ViewList, ref.Reschedule]);
    await fixture.whenStable();
    expect(root.querySelector('[role=dialog]')).toBeNull();
    expect(button('scheduleSession.change')).toBeUndefined();
    permissions.update(p => [...p, ref.RescheduleExamSession]);
    await fixture.whenStable();
    await click('scheduleSession.change');
    detail.mockResolvedValue({ ...session, version: 6, canReschedule: false, rosterLockedAtUtc: submitted });
    invalidated.update(n => n + 1);
    await fixture.whenStable();
    expect(root.querySelector('[role=dialog]')).toBeNull();
    expect(root.textContent).toContain('scheduleSession.frozen');
    expect(button('scheduleSession.change')).toBeUndefined();
    expect(mutate).not.toHaveBeenCalled();
  });

  it('does not write on cancel and refreshes all loaded batches and navigation cache after a save', async () => {
    permissions.update(p => [...p, ref.RescheduleExamSession]);
    let version = 5;
    detail.mockImplementation(async (_, after) => ({ ...rosterBatch(after, version), canReschedule: true }));
    await fixture.whenStable();
    await click('examDetail.loadMore');
    await click('scheduleSession.change');
    const dialog = () => fixture.debugElement.query(By.css('app-reschedule-dialog'));
    dialog().triggerEventHandler('cancel');
    await fixture.whenStable();
    expect(dialog()).toBeNull();
    expect(invalidateSchedules).not.toHaveBeenCalled();
    expect(mutate).not.toHaveBeenCalled();
    await click('scheduleSession.change');
    const proposedDays = root.querySelector<HTMLInputElement>('[name=days]')!;
    proposedDays.value = '5';
    proposedDays.dispatchEvent(new Event('input'));
    version = 6;
    dialog().triggerEventHandler('refresh');
    await fixture.whenStable();
    expect(root.textContent).toContain('scheduleEdit.stale');
    expect(root.querySelector<HTMLInputElement>('[name=days]')?.value).toBe('5');
    const before = detail.mock.calls.length;
    dialog().triggerEventHandler('saved');
    await fixture.whenStable();
    expect(detail.mock.calls.slice(before)).toEqual([[id, null], [id, 'opaque+/==']]);
    expect(root.querySelectorAll('tbody tr')).toHaveLength(40);
    expect(invalidateSchedules).toHaveBeenCalledOnce();
  });

  it('retains the retry deadline but blocks new actions after closure, even when locked', async () => {
    const closed = { ...session, settings: { ...session.settings,
      schedule: { ...schedule, startBeforeUtc: '2021-01-10T08:30:00Z' } } };
    detail.mockResolvedValue(closed);
    await fixture.whenStable();
    expect(root.textContent).toContain('scheduleSession.closed');
    expect(button('examDetail.add')).toBeUndefined();
    expect(button('examDetail.retry')).toBeUndefined();
    expect(root.textContent).toContain('examDetail.deadline');
    detail.mockResolvedValue({ ...closed, rosterLockedAtUtc: submitted });
    await click('examDirectory.refresh');
    expect(root.textContent).toContain('scheduleSession.closedLocked');
    expect(retry).not.toHaveBeenCalled();
  });

  it('requires a new retry review after rescheduling and respects server closure ahead of the browser clock', async () => {
    await fixture.whenStable();
    await click('examDetail.retry');
    await fill();
    expect(root.textContent).toContain('scheduleSession.inherit');
    detail.mockResolvedValue({ ...session, version: 6 });
    invalidated.update(n => n + 1);
    await fixture.whenStable();
    expect(button('examDetail.confirm')).toBeUndefined();
    expect(root.textContent).toContain('examDetail.changed');
    await click('examDetail.review');
    retry.mockRejectedValueOnce(new Error('EXAM_SESSION_WINDOW_CLOSED'));
    await click('examDetail.confirm');
    expect(root.textContent).toContain('scheduleSession.closed');
    expect(root.textContent).not.toContain('examDetail.uncertain');
    expect(button('examDetail.review')?.disabled).toBe(true);
    expect(retry).toHaveBeenCalledOnce();
  });

  it('distinguishes no graded results from a recorded zero and hides both on access loss', async () => {
    const snapshot = (meanPercentage: number | null, gradedCount: number): SessionResults => ({
      ...session,
      roster: {
        ...session.roster,
        summary: { ...session.roster.summary, gradedCount, meanPercentage },
      },
    });
    detail.mockResolvedValue(snapshot(null, 0));
    await fixture.whenStable();
    expect(root.textContent).toContain('examDetail.noGrades');
    expect(root.textContent).not.toContain('Mean ');
    detail.mockResolvedValue(snapshot(0, 1));
    await click('examDirectory.refresh');
    expect(root.textContent).not.toContain('examDetail.noGrades');
    expect(root.textContent).toContain('Mean 0% of 1');
    detail.mockResolvedValue(snapshot(null, 0));
    permissions.set([ref.ViewExamSession, ref.ViewList]);
    await fixture.whenStable();
    expect(root.textContent).not.toContain('examDetail.noGrades');
    expect(root.textContent).not.toContain('Mean ');
  });

  it('removes results, actions and drafts on a grant change, then the roster on sign-out', async () => {
    await fixture.whenStable();
    await click('examDetail.add');
    await fill();
    permissions.set([ref.ViewExamSession, ref.ViewList]);
    await fixture.whenStable();
    expect(root.textContent).not.toContain('98.81%');
    expect(root.textContent).not.toContain('0/24');
    expect(root.querySelector('a[href^="/ref-tests/"]')).toBeNull();
    expect(button('examDetail.add')).toBeUndefined();
    expect(button('examDetail.retry')).toBeUndefined();
    expect(button('examDetail.confirm')).toBeUndefined();
    permissions.set([]);
    await fixture.whenStable();
    expect(root.textContent).toContain('examDetail.denied');
    expect(root.textContent).not.toContain('Sample');
    expect(add).not.toHaveBeenCalled();
  });

  it.each([
    { action: 'examDetail.add', required: ref.AddExamSessionEntries, other: ref.RetryExamSessionEntries },
    { action: 'examDetail.retry', required: ref.RetryExamSessionEntries, other: ref.AddExamSessionEntries },
  ])('keeps the $action review until its own grant is lost', async ({ action, required, other }) => {
    permissions.update(list => [...list, Permissions.AuditLogs.View]);
    await fixture.whenStable();
    await click(action);
    await fill();
    const component = fixture.componentInstance;
    const reviewed = component['reviewed']();
    expect(reviewed).not.toBeNull();
    permissions.update(list => list.filter(grant => grant !== Permissions.AuditLogs.View && grant !== other));
    await fixture.whenStable();
    expect(component['reviewed']()).toBe(reviewed);
    expect(root.textContent).toContain('row@example.invalid');
    expect(button('examDetail.confirm')).toBeDefined();
    permissions.update(list => list.filter(grant => grant !== required));
    await fixture.whenStable();
    expect(component['reviewed']()).toBeNull();
    expect(component['target']()).toBeNull();
    // The form adds a symbol for row identity. Check every participant field.
    expect(component['people']().map(row => Object.fromEntries(Object.entries(row))))
      .toEqual([{ firstName: '', lastName: '', email: '' }]);
    expect(root.querySelector('#editor')).toBeNull();
    expect(add).not.toHaveBeenCalled();
    expect(retry).not.toHaveBeenCalled();
  });

  it('focuses the first invalid field and associates only that field with its error', async () => {
    await fixture.whenStable();
    await click('examDetail.add');
    enterRow(0, ['First', 'Row', 'first@example.invalid']);
    await click('examDetail.more');
    enterRow(1, ['Second', 'Row', 'invalid']);
    await click('examDetail.review');

    const email = root.querySelectorAll<HTMLInputElement>('input[type=email]')[1];
    expect(document.activeElement).toBe(email);
    expect(root.querySelectorAll('input[aria-invalid=true]')).toHaveLength(1);
    expect(email.labels?.[0].textContent).toContain('ref_tests.create.form.users.email');
    const description = email.getAttribute('aria-describedby')!.split(' ');
    expect(root.querySelector('#' + description[0])?.textContent).toContain('email_invalid');
    expect(description).toContain('entry-error');

    enterRow(1, ['Second', ' ', 'FIRST@example.invalid']);
    await click('examDetail.review');
    expect(document.activeElement).toBe(root.querySelectorAll('fieldset')[1].querySelectorAll('input')[1]);
    expect(email.hasAttribute('aria-describedby')).toBe(false);
    enterRow(1, ['Second', 'Row', 'FIRST@example.invalid']);
    await click('examDetail.review');
    expect(document.activeElement).toBe(root.querySelector('#editor'));
    const review = root.querySelector('section[aria-labelledby=editor]')!;
    const rows = review.querySelectorAll('ol li');
    expect(rows).toHaveLength(2);
    for (const row of rows) expect(row.textContent).toContain('examReview.duplicate');
    expect(Array.from(review.querySelectorAll('button'), b => b.textContent?.trim())).toEqual([
      'examReview.back', 'common.cancel', 'examDetail.confirm',
    ]);
    await click('examReview.back');
    expect(root.querySelectorAll<HTMLInputElement>('input[type=email]')[1].value).toBe('FIRST@example.invalid');
    expect(add).not.toHaveBeenCalled();
  });

  it('keeps focus beside removed rows and falls back to the heading if the initiating button is hidden', async () => {
    await fixture.whenStable();
    const origin = button('examDetail.add')!;
    await click('examDetail.add');
    await click('examDetail.more');
    await click('examDetail.more');
    const rows = () => root.querySelectorAll('fieldset');
    expect(document.activeElement).toBe(rows()[2].querySelector('input'));
    expect(button('examDetail.loadMore')?.disabled).toBe(true);
    enterRow(2, ['Last', 'Row', 'last@example.invalid']);
    const remove = rows()[1].querySelector('button')!;
    expect(remove.getAttribute('aria-label')).toContain('remove_participant 2');
    remove.click();
    await fixture.whenStable();
    expect(rows()).toHaveLength(2);
    expect(document.activeElement).toBe(rows()[1].querySelector('input'));
    expect(rows()[1].querySelector('input')?.value).toBe('Last');
    rows()[1].querySelector('button')!.click();
    await fixture.whenStable();
    expect(document.activeElement).toBe(rows()[0].querySelector('input'));
    expect(rows()[0].querySelector('button')).toBeNull();
    origin.hidden = true;
    await click('common.cancel');
    expect(document.activeElement).toBe(root.querySelector('h1'));
    expect(button('examDetail.loadMore')?.disabled).toBe(false);
    expect(add).not.toHaveBeenCalled();
  });

  it('closes a reviewed addition on lock but keeps an eligible retry available', async () => {
    await fixture.whenStable();
    await click('examDetail.add');
    await fill();
    detail.mockResolvedValue({ ...session, rosterLockedAtUtc: submitted });
    invalidated.update(n => n + 1);
    await fixture.whenStable();
    expect(root.querySelector('#editor')).toBeNull();
    expect(button('examDetail.add')).toBeUndefined();
    expect(root.querySelector('[role=alert]')?.textContent).toContain('examDetail.locked');
    expect(document.activeElement).toBe(root.querySelector('h1'));
    const origin = button('examDetail.retry')!;
    await click('examDetail.retry');
    await click('common.cancel');
    expect(document.activeElement).toBe(origin);
    expect(add).not.toHaveBeenCalled();
    expect(retry).not.toHaveBeenCalled();
  });

  it('announces saving and blocks repeated confirmation or cancellation until the receipt arrives', async () => {
    let finish!: (value: typeof receipt) => void;
    const pending = new Promise<typeof receipt>(resolve => { finish = resolve; });
    add.mockReturnValueOnce(pending);
    await fixture.whenStable();
    await click('examDetail.add');
    await fill();
    const confirm = button('examDetail.confirm')!;
    confirm.click();
    TestBed.tick();
    expect(confirm.querySelector('[aria-live=polite]')?.textContent).toContain('common.saving');
    expect(root.querySelector('form button:enabled')).toBeNull();
    confirm.click();
    expect(add).toHaveBeenCalledOnce();
    finish(receipt);
    await pending;
    await fixture.whenStable();
    expect(root.querySelector('#editor')).toBeNull();
    expect(root.textContent).toContain('Saved 1, failed 0');
  });

  it('purges the editor and roster immediately and ignores a retired confirmation', async () => {
    let finish!: (value: typeof receipt) => void;
    add.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    await fixture.whenStable();
    await click('examDetail.add');
    await fill();
    button('examDetail.confirm')!.click();
    TestBed.tick();
    expect(add).toHaveBeenCalledOnce();
    owner.abort();
    permissions.set([]);
    retire();
    const component = fixture.componentInstance;
    expect(component['reviewed']()).toBeNull();
    expect(component['people']()).toEqual([{ firstName: '', lastName: '', email: '' }]);
    expect(component['entries']()).toEqual([]);
    finish(receipt);
    await fixture.whenStable();
    expect(component['receipt']()).toBeNull();
    expect(component['notice']()).toBe('');
    expect(component['sending']()).toBe(false);
    expect(detail).toHaveBeenCalledOnce();
    expect(root.querySelector('#editor')).toBeNull();
  });

  it('offers only the existing failed row after lock and preserves its position on another failure', async () => {
    detail.mockResolvedValue({ ...session, rosterLockedAtUtc: submitted });
    retry.mockResolvedValue({ ...receipt, accepted: 0, failed: 1,
      rows: [{ entryId: entry, rowKey: 'key', failure: 'BUILD' }] });
    await fixture.whenStable();
    expect(button('examDetail.add')).toBeUndefined();
    await click('examDetail.retry');
    expect(document.activeElement).toBe(root.querySelector('input'));
    expect(root.querySelector('legend')?.textContent).toContain('Row 13');
    await fill();
    expect(retry).not.toHaveBeenCalled();
    await click('examDetail.confirm');
    expect(retry).toHaveBeenCalledOnce();
    const input = retry.mock.calls[0][0];
    expect(input.sessionId).toBe(id);
    expect(input.rows[0]).toMatchObject({ entryId: entry, expectedVersion: 3 });
    expect(input.rows[0]).not.toHaveProperty('rowKey');
    expect(root.querySelector('section[role=status]')?.textContent).toContain('Row 13');
    expect(root.textContent).toContain('Saved 0, failed 1');
    expect(detail).toHaveBeenCalledTimes(2);
  });

  it('reports invalid rows, restores focus on cancel and replays an uncertain addition with identical keys', async () => {
    add.mockRejectedValueOnce(new Error('EXAM_SESSION_RETRYABLE'));
    await fixture.whenStable();
    await click('examDetail.add');
    await click('examDetail.review');
    expect(root.querySelector('[role=alert]')?.textContent).toContain('examDetail.invalid');
    expect(document.activeElement).toBe(root.querySelector('input'));
    await click('common.cancel');
    expect(document.activeElement).toBe(button('examDetail.add'));
    await click('examDetail.add');
    await fill();
    expect(add).not.toHaveBeenCalled();
    await click('examDetail.confirm');
    expect(button('examReview.back')).toBeUndefined();
    expect(root.textContent).toContain('examDetail.uncertain');
    disabled.set(['AddSessionEntries']);
    await fixture.whenStable();
    await click('common.retry');
    expect(add).toHaveBeenCalledTimes(2);
    expect(add.mock.calls[0][0]).toBe(add.mock.calls[1][0]);
    expect(add.mock.calls[1][1]).toBe(true);
    expect(add.mock.calls[0][0]).toMatchObject({ sessionId: id, expectedVersion: 5 });
    expect(root.textContent).toContain('Saved 1, failed 0');
    expect(root.querySelector('input')).toBeNull();
  });

  it('refetches after a conflict, requires fresh review and rejects a double submit', async () => {
    add.mockRejectedValueOnce(new Error('EXAM_SESSION_STALE'));
    await fixture.whenStable();
    await click('examDetail.add');
    await fill();
    detail.mockResolvedValue({ ...session, version: 6 });
    const confirm = button('examDetail.confirm')!;
    confirm.click();
    confirm.click();
    await fixture.whenStable();
    expect(add).toHaveBeenCalledOnce();
    expect(root.textContent).toContain('examDetail.changed');
    expect(detail).toHaveBeenCalledTimes(2);
    await click('examDetail.review');
    await click('examDetail.confirm');
    expect(add.mock.calls[1][0].expectedVersion).toBe(6);
    expect(add.mock.calls[0][0].requestId).not.toBe(add.mock.calls[1][0].requestId);
  });

  it('refreshes again after a write when an older background read is pending', async () => {
    await fixture.whenStable();
    await click('examDetail.add');
    await fill();
    let finish!: (value: SessionDetail) => void;
    detail.mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
    invalidated.update(n => n + 1);
    TestBed.tick();
    expect(detail).toHaveBeenCalledTimes(2);
    button('examDetail.confirm')!.click();
    await Promise.resolve();
    TestBed.tick();
    finish(session);
    await fixture.whenStable();
    expect(detail).toHaveBeenCalledTimes(3);
  });

  it('shows expired and cooled-down rows without a retry action', async () => {
    detail.mockResolvedValue({ ...session, roster: { ...session.roster, nodes: [
      { ...failed, retryExpiresAtUtc: '2021-01-10T08:30:00Z' },
      { ...failed, id: 'blocked', retryBlockedUntilUtc: '2099-01-04T08:30:00Z' },
    ] } });
    await fixture.whenStable();
    expect(root.textContent).toContain('examDetail.expired');
    expect(root.textContent).toContain('examDetail.blocked');
    expect(button('examDetail.retry')).toBeUndefined();
  });

  it('recovers on reconnect and rechecks the header if a start races the page read', async () => {
    online.set(false);
    await fixture.whenStable();
    expect(root.textContent).toContain('examDetail.offline');
    expect(detail).not.toHaveBeenCalled();
    detail.mockRejectedValueOnce(new Error('EXAM_SESSION_CHANGED'));
    online.set(true);
    await fixture.whenStable();
    expect(detail).toHaveBeenCalledTimes(2);
    expect(root.textContent).toContain('examDetail.changed');
    detail.mockRejectedValueOnce(new Error('EXAM_SESSION_DENIED'));
    await click('examDirectory.refresh');
    expect(root.textContent).not.toContain('Sample');
    expect(root.textContent).toContain('examDetail.denied');
  });
});
