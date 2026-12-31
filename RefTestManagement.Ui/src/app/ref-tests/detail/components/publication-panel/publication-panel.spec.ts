import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { of, Subject, throwError } from 'rxjs';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { GetRefTestByIdQuery, SessionHeaderFragment } from '../../../../../../graphql/generated';
import { Permissions } from '../../../../auth/models/permissions';
import { Auth } from '../../../../auth/services/auth';
import { PermissionsService } from '../../../../auth/services/permissions';
import { Banner } from '../../../../services/banner';
import { FeatureCapabilities } from '../../../../services/feature-capabilities';
import { PublicationData, PublicationPreview } from '../../../services/publication-data';
import { PublicationPanel } from './publication-panel';

const grants = Permissions.RefTests;
const deadline = '2026-03-16T13:00:00Z';
const test: NonNullable<Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>['publication']> = {
  policy: { score: 'MANUAL', review: 'MANUAL', origin: 'DEFAULT', frozenAtUtc: deadline, revision: 1 },
  examSessionId: null, cycle: null, closedAtUtc: null, nextCheckUtc: null, answerKeyExposed: false,
  scorePublishedAtUtc: null, reviewPublishedAtUtc: null, scoreTrigger: null, reviewTrigger: null,
  scoreCycle: null, reviewCycle: null, scoreBlock: 'AWAITING_STAFF', reviewBlock: 'AWAITING_SCORE', needsReview: false,
};
const session: NonNullable<SessionHeaderFragment['publication']> = {
  policy: test.policy, cycle: 1, closedAtUtc: deadline, nextCheckUtc: null, latestStartBeforeUtc: deadline,
  answerKeyExposed: false, runningCount: 0, completedCount: 21, scoresPublished: 0, reviewsPublished: 0,
  needsReviewCount: 0, closeBlock: null,
};
const row: PublicationPreview['rows'][number] = {
  fullName: 'Example', completed: true, previouslyScored: false, previouslyReviewed: false,
  releasesScore: true, releasesReview: false, reason: 'NONE', notification: 'SCORE', needsReview: false,
};
const receipt = { scoresReleased: 1, reviewsReleased: 0, notifications: 1, replayed: false, refreshFailed: false };

function page(values: Partial<PublicationPreview> = {}): PublicationPreview {
  return {
    fingerprint: 'review', expiresAtUtc: new Date(Date.now() + 240_000).toISOString(),
    cycle: null, closed: false, eligible: 1, alreadyReleased: 0, excluded: 0, blocked: 0,
    scores: 1, reviews: 0, scoreEmails: 1, reviewEmails: 0, implicitReview: false, totalCount: 1,
    rows: [row], ...values,
  };
}

describe('PublicationPanel', () => {
  const permissions = signal<string[]>([]);
  const actor = signal({ sub: 'staff' });
  const preview = vi.fn();
  const publish = vi.fn();
  const refresh = vi.fn();
  const reload = vi.fn();
  const banner = { success: vi.fn(), warning: vi.fn(), error: vi.fn() };
  let fixture: ComponentFixture<PublicationPanel>;
  let root: HTMLElement;

  beforeEach(() => {
    vi.resetAllMocks();
    preview.mockReturnValue(of(page()));
    publish.mockReturnValue(of(receipt));
    permissions.set([grants.ViewList, grants.ViewExamSession, grants.ViewDetail, grants.PublishResults, grants.ViewDetailQuestions]);
    actor.set({ sub: 'staff' });
    TestBed.configureTestingModule({
      imports: [PublicationPanel],
      providers: [
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: PublicationData, useValue: { preview, publish } },
        { provide: FeatureCapabilities, useValue: { has: () => false, status: signal('unavailable') } },
        { provide: PermissionsService, useValue: {
          hasPermission: (key: string) => permissions().includes(key), refresh,
        } },
        { provide: Auth, useValue: { user: actor } },
        { provide: Banner, useValue: banner },
      ],
    });
    fixture = TestBed.createComponent(PublicationPanel);
    fixture.componentRef.setInput('targetId', 'target');
    fixture.componentRef.setInput('publication', test);
    fixture.componentInstance.refreshRequested.subscribe(reload);
    fixture.detectChanges();
    root = fixture.nativeElement;
  });

  function button(key: string) {
    return Array.from(root.querySelectorAll('button')).find(b => b.textContent.trim() === key);
  }

  function click(key: string) {
    button(key)!.click();
    fixture.detectChanges();
  }

  function state(value: typeof test | typeof session) {
    fixture.componentRef.setInput('publication', value);
    fixture.detectChanges();
  }

  it('honors an owed review even when staff question browsing and email are unavailable', () => {
    permissions.set([grants.ViewDetail, grants.PublishResults, grants.ViewDetailQuestions]);
    preview.mockReturnValue(of(page({ scores: 1, reviews: 1 })));
    click('publicationPanel.preview.BOTH');
    click('publicationPanel.confirm');
    expect(publish).toHaveBeenCalledWith(
      { session: false, id: 'target', action: 'BOTH' }, 'review', expect.any(String),
    );
    expect(reload).toHaveBeenCalledOnce();
  });

  it('keeps sending and publishing distinct and never offers a standalone release for a session child', () => {
    permissions.set([grants.ViewDetail, grants.SendResults, grants.ConfigurePublication]);
    fixture.detectChanges();
    expect(root.querySelector('button')).toBeNull();
    permissions.update(list => [...list, grants.PublishResults]);
    fixture.detectChanges();
    expect(button('publicationPanel.preview.SCORE')).toBeDefined();
    expect(button('publicationPanel.preview.BOTH')).toBeUndefined();
    state({ ...test, examSessionId: 'session' });
    expect(root.querySelector('button')).toBeNull();
    expect(root.textContent).toContain('publicationPanel.inSession');
    state(session);
    expect(root.querySelector('button')).toBeNull();
  });

  it('distinguishes estimated and committed close, including manual legacy exceptions', () => {
    state({ ...session, closedAtUtc: null, closeBlock: 'AWAITING_SUBMISSIONS' });
    expect(root.textContent).toContain('publicationPanel.earliest');
    expect(root.textContent).toContain('publicationPanel.reason.AWAITING_SUBMISSIONS');
    expect(button('publicationPanel.preview.BOTH')).toBeUndefined();
    state({ ...session, scoresPublished: 21, policy: { ...session.policy, review: 'SESSION_CLOSE', origin: 'UPGRADE' } });
    expect(root.textContent).toContain('publicationPanel.closed');
    expect(button('publicationPanel.preview.REVIEW')).toBeDefined();
  });

  it('requires question access for implicit review and warns before making it available', () => {
    permissions.update(list => list.filter(p => p !== grants.ViewDetailQuestions));
    state({ ...session, policy: { ...session.policy, review: 'SESSION_CLOSE' } });
    expect(root.querySelector('button')).toBeNull();
    permissions.update(list => [...list, grants.ViewDetailQuestions]);
    fixture.detectChanges();
    preview.mockReturnValue(of(page({ implicitReview: true, reviews: 1 })));
    click('publicationPanel.preview.SCORE');
    expect(root.querySelector('[role=alert]')?.textContent).toContain('publicationPanel.implicit');
    expect(publish).not.toHaveBeenCalled();
    permissions.update(list => list.filter(p => p !== grants.ViewDetailQuestions));
    fixture.detectChanges();
    expect(root.textContent).not.toContain('Example');
    expect(refresh).toHaveBeenCalled();
    expect(reload).toHaveBeenCalled();
  });

  it('restores keyboard focus after Escape without publication', async () => {
    const trigger = button('publicationPanel.preview.BOTH')!;
    trigger.focus();
    click('publicationPanel.preview.BOTH');
    await fixture.whenStable();
    const dialog = root.querySelector<HTMLElement>('[role=dialog]')!;
    expect(dialog.hasAttribute('aria-labelledby')).toBe(true);
    dialog.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    fixture.detectChanges();
    expect(root.querySelector('[role=dialog]')).toBeNull();
    expect(document.activeElement).toBe(trigger);
    expect(publish).not.toHaveBeenCalled();
  });

  it('keeps the original fingerprint while paging and confirms once for the full group', () => {
    state(session);
    const group = page({ eligible: 21, totalCount: 21, scores: 21, excluded: 2, rows: Array(20).fill(row) });
    preview.mockReturnValueOnce(of(group)).mockReturnValueOnce(of({ ...group, rows: [{ ...row, fullName: 'Last' }] }));
    click('publicationPanel.preview.SCORE');
    expect(root.querySelectorAll('li')).toHaveLength(20);
    click('common.next');
    const scope = { id: 'target', session: true, action: 'SCORE' };
    expect(preview).toHaveBeenLastCalledWith(scope, 20, 'review');
    expect(root.textContent).toContain('Last');
    expect(document.activeElement).toBe(root.querySelector('[role=status]'));
    const result = new Subject<typeof receipt>();
    publish.mockReturnValue(result);
    click('publicationPanel.confirm');
    click('publicationPanel.confirm');
    expect(publish).toHaveBeenCalledExactlyOnceWith(scope, 'review', expect.any(String));
    result.next({ ...receipt, scoresReleased: 21, refreshFailed: true });
    fixture.detectChanges();
    expect(banner.warning).toHaveBeenCalled();
    expect(reload).toHaveBeenCalledTimes(1);
    expect(root.querySelector('[role=dialog]')).toBeNull();
  });

  it('replays the exact confirmation after a lost response', () => {
    publish.mockReturnValueOnce(throwError(() => new Error('failed')));
    click('publicationPanel.preview.SCORE');
    click('publicationPanel.confirm');
    expect(root.textContent).toContain('publicationPanel.uncertain');
    click('common.retry');
    expect(publish.mock.calls[0]).toEqual(publish.mock.calls[1]);
    expect(preview).toHaveBeenCalledTimes(1);
    expect(banner.success).toHaveBeenCalledTimes(1);
  });

  it('discards an expired or superseded preview and rechecks eligibility before confirming again', () => {
    preview.mockReturnValueOnce(of(page({ expiresAtUtc: '2000-01-01T00:00:00Z' })));
    click('publicationPanel.preview.SCORE');
    expect(button('publicationPanel.confirm')).toBeUndefined();
    expect(reload).toHaveBeenCalledTimes(1);
    publish.mockReturnValueOnce(throwError(() => new Error('stale')));
    click('publicationPanel.preview.SCORE');
    click('publicationPanel.confirm');
    expect(button('publicationPanel.confirm')).toBeUndefined();
    expect(reload).toHaveBeenCalledTimes(2);
    preview.mockReturnValueOnce(of(page({ eligible: 0 })));
    click('publicationPanel.preview.SCORE');
    expect(button('publicationPanel.confirm')).toBeUndefined();
    expect(root.textContent).toContain('publicationPanel.none');
    expect(publish).toHaveBeenCalledTimes(1);
  });

  it('ignores a late roster response after staff identity changes', () => {
    const late = new Subject<PublicationPreview>();
    preview.mockReturnValue(late);
    click('publicationPanel.preview.SCORE');
    actor.set({ sub: 'another' });
    fixture.detectChanges();
    late.next(page());
    fixture.detectChanges();
    expect(root.textContent).not.toContain('Example');
    expect(button('publicationPanel.confirm')).toBeUndefined();
    expect(reload).toHaveBeenCalled();
  });

  it('discards the previous cohort after withdrawal even if publishing remains available', () => {
    state(session);
    click('publicationPanel.preview.SCORE');
    expect(root.textContent).toContain(row.fullName);
    state({ ...session, completedCount: 20 });
    expect(root.textContent).not.toContain(row.fullName);
    expect(publish).not.toHaveBeenCalled();
    expect(reload).toHaveBeenCalledOnce();
  });

  it('discards a preview when a live update publishes the score and shows the actual date in Brussels', () => {
    TestBed.inject(TranslateService).setTranslation('en', { publicationPanel: { released: '{{date}}' } });
    click('publicationPanel.preview.SCORE');
    state({ ...test, scorePublishedAtUtc: deadline, scoreBlock: null, reviewBlock: 'AWAITING_STAFF' });
    expect(root.querySelector('[role=dialog]')).toBeNull();
    expect(root.textContent).toContain('14:00:00 · Europe/Brussels (UTC+01:00)');
    expect(button('publicationPanel.preview.SCORE')).toBeUndefined();
    expect(button('publicationPanel.preview.REVIEW')).toBeDefined();
    expect(reload).toHaveBeenCalled();
    expect(publish).not.toHaveBeenCalled();
  });
});
