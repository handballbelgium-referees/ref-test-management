import { computed, signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { firstValueFrom, of } from 'rxjs';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { Permissions } from '../auth/models/permissions';
import { PermissionsService } from '../auth/services/permissions';
import { ExamSessionData, SessionDetail, SessionResults } from './exam-session-data';
import { ExamSessionDetail } from './exam-session-detail';

const ref = Permissions.RefTests;
const id = '10000000-0000-0000-0000-000000000001';
const entry = '10000000-0000-0000-0000-000000000002';
const submitted = '2026-01-03T08:30:00Z';
const failed = {
  id: entry, position: 13, submittedAtUtc: submitted, version: 3, excluded: false,
  status: null, failure: 'BUILD' as const, retryExpiresAtUtc: '2099-01-10T08:30:00Z',
  retryBlockedUntilUtc: null, refTestId: null, name: null, email: null,
  percentage: null, questionScore: null, answerScore: null, answerTotal: null,
};
const session: SessionResults = {
  id, version: 5, name: 'Spring', title: 'Weekend', createdAtUtc: submitted, rosterLockedAtUtc: null,
  settings: {
    numberOfQuestions: 20, maxTimeInMinutes: 45, selection: 'SHARED_RANDOM',
    sendAutomatedInvitations: true, sendAutomatedResults: false, scheduledAt: null,
  },
  roster: {
    totalCount: 123,
    pageInfo: { hasNextPage: true, endCursor: 'opaque+/==' },
    summary: {
      confirmedCount: 123, rosterCount: 123, removedCount: 0, excludedCount: 1, uncreatedCount: 2,
      pendingApproval: 5, rejected: 3, pending: 10, inProgress: 12, completed: 86, expired: 4,
      withdrawnCount: 1, anonymizedCount: 0, gradedCount: 84, meanPercentage: 8300 / 84,
    },
    nodes: [
      { ...failed, id: 'completed', status: 'COMPLETED', name: 'Sample', refTestId: 'ref-id',
        failure: null, percentage: 0, questionScore: 0, answerScore: 0, answerTotal: 24 },
      failed,
    ],
  },
};
const receipt = { sessionId: id, version: 6, accepted: 1, failed: 0, replayed: false, rows: [] };

describe('ExamSessionDetail', () => {
  let fixture: ComponentFixture<ExamSessionDetail>;
  let root: HTMLElement;
  const online = signal(true);
  const invalidated = signal(0);
  const permissions = signal<string[]>([]);
  const detail = vi.fn<(id: string, cursor: string | null) => Promise<SessionDetail | null>>();
  const add = vi.fn();
  const retry = vi.fn();
  const takeReceipt = vi.fn();

  beforeEach(async () => {
    permissions.set([ref.ViewExamSession, ref.ViewList, ref.ViewDetail, ref.Create,
      ref.AddExamSessionEntries, ref.RetryExamSessionEntries]);
    online.set(true);
    invalidated.set(0);
    detail.mockReset().mockResolvedValue(session);
    takeReceipt.mockReset().mockReturnValue(null);
    add.mockReset().mockResolvedValue(receipt);
    retry.mockReset().mockResolvedValue(receipt);
    TestBed.configureTestingModule({
      imports: [ExamSessionDetail],
      providers: [
        provideRouter([]), provideTranslateService({ fallbackLang: 'en' }),
        { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ id })) } },
        { provide: PermissionsService, useValue: { hasPermission: (p: string) => permissions().includes(p) } },
        { provide: ExamSessionData, useValue: { detail, takeReceipt, add, retry,
          online, invalidated, accessKey: computed(() => permissions().join('|')) } },
      ],
    });
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('en', { examDetail: {
      mean: 'Mean {{mean}} of {{count}}', row: 'Row {{number}}',
      receipt: 'Saved {{accepted}}, failed {{failed}}',
    } });
    await firstValueFrom(translate.use('en'));
    fixture = TestBed.createComponent(ExamSessionDetail);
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

  it('uses the full summary, recorded zero and server cursor, never the default question denominator', async () => {
    await fixture.whenStable();
    expect(root.querySelector('dl')?.textContent).toContain('86');
    expect(root.querySelector('header h1')?.textContent).toContain(session.name);
    expect(root.querySelector('header time')?.getAttribute('datetime')).toBe(submitted);
    expect(root.querySelector('header')?.textContent).toContain('examDirectory.open');
    expect(root.querySelector('a[href="/"]')?.textContent).toContain('ref_tests.create.back');
    expect(root.querySelector('details summary')?.textContent).toContain('examDetail.settings');
    expect(root.querySelector('nav [aria-current=page]')).not.toBeNull();
    expect(root.textContent).toContain('Mean 98.81% of 84');
    expect(root.textContent).toContain('0%');
    expect(root.textContent).toContain('0/24');
    expect(root.textContent).not.toContain('0/20');
    expect(root.querySelector('a[href="/ref-tests/ref-id"]')).not.toBeNull();
    await click('common.next');
    expect(detail).toHaveBeenLastCalledWith(id, 'opaque+/==');
    expect(document.activeElement).toBe(root.querySelector('h1'));
    await click('common.previous');
    expect(detail).toHaveBeenLastCalledWith(id, null);
  });

  it('keeps ungraded, failed and excluded entries in order without moving scores between rows', async () => {
    const completed = session.roster.nodes[0];
    const nodes = [
      { ...completed, id: 'ungraded', position: 11, percentage: null, questionScore: null, answerScore: null },
      failed,
      { ...completed, id: 'excluded', position: 14, excluded: true, name: null, refTestId: null },
      { ...completed, position: 15 },
      { ...completed, id: 'graded', position: 16, percentage: 75, questionScore: 15, answerScore: 18 },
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
    expect(rows[4].cells[3].textContent).toContain('18/24');
    expect(root.querySelectorAll('tbody button')).toHaveLength(1);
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
    expect(root.querySelector('nav button:enabled')).toBeNull();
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
    expect(root.querySelector('nav button:enabled')).not.toBeNull();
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
    await click('common.retry');
    expect(add).toHaveBeenCalledTimes(2);
    expect(add.mock.calls[0][0]).toBe(add.mock.calls[1][0]);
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
