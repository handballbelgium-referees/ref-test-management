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

  async function fill() {
    const inputs = root.querySelectorAll('input');
    expect(inputs).toHaveLength(3);
    ['Test', 'Row', 'row@example.invalid'].forEach((value, i) => {
      inputs[i].value = value;
      inputs[i].dispatchEvent(new Event('input'));
    });
    await fixture.whenStable();
    await click('examDetail.review');
  }

  it('uses the full summary, recorded zero and server cursor, never the default question denominator', async () => {
    await fixture.whenStable();
    expect(root.querySelector('dl')?.textContent).toContain('86');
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
