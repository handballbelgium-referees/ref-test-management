import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { ApolloLink } from '@apollo/client';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { provideApollo } from 'apollo-angular';
import { firstValueFrom, NEVER, of, throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { createAppApolloCache } from '../app.config';
import { routes } from '../app.routes';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';

const id = '10000000-0000-0000-0000-000000000001';
const closed = '2026-03-01T10:00:00Z';
const permissions = Permissions.RefTests;

/** The loaded roster page is intentionally empty. The preview has its own server-side cohort. */
async function open() {
  const grants = signal<string[]>([...ExamSessionAccess.detail, permissions.ViewDetail,
    permissions.PublishResults, permissions.ViewDetailQuestions]);
  const submits: unknown[] = [];
  const previews: unknown[] = [];
  let reads = 0;
  let creationReads = 0;
  const cache = createAppApolloCache();
  const link = new ApolloLink(({ operationName, variables }) => {
    if (operationName === 'GetExamCreationDefaults') creationReads++;
    if (operationName === 'ExamSessionsInvalidated') return NEVER;
    if (operationName === 'GetExamSessionResults') {
      reads++;
      return of({ data: { examSession: {
        __typename: 'ExamSession', id, version: 1, title: 'Winter', name: 'Sitting',
        createdAtUtc: closed, rosterLockedAtUtc: closed,
        settings: {
          selection: 'SHARED_RANDOM', numberOfQuestions: 20, maxTimeInMinutes: 45, scheduledAt: null,
          sendAutomatedInvitations: true, sendAutomatedResults: true,
          schedule: { mode: 'AS_SOON_AS_ELIGIBLE', invitationAtUtc: null, timeZoneId: 'UTC',
            opensAtUtc: '2026-02-28T10:00:00Z', startBeforeUtc: closed, validitySeconds: 86400 },
          scoringPolicy: null,
        },
        publication: {
          policy: { score: 'MANUAL', review: 'SESSION_CLOSE', origin: 'OVERRIDE', revision: 1, frozenAtUtc: closed },
          cycle: 1, closedAtUtc: closed, nextCheckUtc: null, latestStartBeforeUtc: closed, closeBlock: null,
          completedCount: 21, runningCount: 0, scoresPublished: submits.length ? 21 : 0,
          reviewsPublished: submits.length ? 21 : 0, answerKeyExposed: !!submits.length, needsReviewCount: 0,
        },
        roster: {
          totalCount: 21, pageInfo: { hasNextPage: false, endCursor: null }, nodes: [],
          summary: { confirmedCount: 21, rosterCount: 21, completed: 21, gradedCount: 21, meanPercentage: 80,
            removedCount: 0, excludedCount: 0, uncreatedCount: 0, deliveredCount: 21, pendingApproval: 0,
            rejected: 0, pending: 0, inProgress: 0, expired: 0, withdrawnCount: 0, anonymizedCount: 0 },
        },
      } } });
    }
    if (operationName === 'PreviewExamSessionPublication') {
      previews.push(variables);
      const offset = Number(variables['offset']);
      return of({ data: { previewExamSessionPublication: {
        fingerprint: 'reviewed', expiresAtUtc: new Date(Date.now() + 300000).toISOString(),
        cycle: 1, closed: true, eligible: 21, alreadyReleased: 0, excluded: 0, blocked: 0, scores: 21, reviews: 21,
        scoreEmails: 0, reviewEmails: 21, implicitReview: true, totalCount: 21,
        rows: Array.from({ length: offset ? 1 : 20 }, (_, i) => ({
          fullName: 'Affected row ' + (offset + i + 1), completed: true, previouslyScored: false,
          previouslyReviewed: false, releasesScore: true, releasesReview: true,
          notification: 'FULL_REVIEW', needsReview: false, reason: 'NONE',
        })),
      } } });
    }
    if (operationName === 'PublishExamSessionResults') {
      submits.push(variables['input']);
      if (submits.length === 1) return throwError(() => new Error('Response lost'));
      return of({ data: { publishExamSessionResults: { publicationConfirmation: {
        scoresReleased: 21, reviewsReleased: 21, notifications: 21, replayed: true, refreshFailed: false,
      } } } });
    }
    throw new Error('Unexpected publication operation');
  });
  TestBed.configureTestingModule({
    providers: [
      { provide: FeatureCapabilities, useValue: {
        has: () => true, status: signal('ready'), reportFormats: signal(['PDF', 'XLSX']), refresh: vi.fn().mockResolvedValue(undefined),
      } },
      provideRouter(routes), provideTranslateService({ fallbackLang: 'en' }),
      provideApollo(() => ({ link, cache }), { useMutationLoading: true }),
      { provide: Auth, useValue: {
        authenticationState$: of({ status: 'authenticated' }), authenticationState: signal({ status: 'authenticated' }),
        isAuthenticated: signal(true), user: signal({ sub: 'staff' }),
      } },
      { provide: PermissionsService, useValue: {
        permissions: grants, refresh: vi.fn(), hasPermission: (key: string) => grants().includes(key),
      } },
    ],
  });
  const translate = TestBed.inject(TranslateService);
  translate.setTranslation('en', {});
  await firstValueFrom(translate.use('en'));
  const harness = await RouterTestingHarness.create('/exam-sessions/' + id);
  const settle = () => harness.fixture.whenStable();
  await settle();
  const root = harness.fixture.nativeElement as HTMLElement;
  const button = (key: string) => [...root.querySelectorAll('button')].find(item => item.textContent.trim() === key);
  async function click(key: string) {
    const control = button(key);
    expect(control?.disabled, key).toBe(false);
    control!.click();
    await settle();
  }
  return { root, click, button, grants, previews, submits, cache, reads: () => reads, creationReads: () => creationReads, settle };
}

describe('Publication through the session route', () => {
  it('retains the cohort and request ID on a retry, then reloads the authorized detail', async () => {
    const h = await open();
    await h.click('publicationPanel.preview.SCORE');
    expect(h.root.textContent).toContain('publicationPanel.implicit');
    await h.click('common.next');
    expect(h.root.textContent).toContain('Affected row 21');
    expect(h.previews[1]).toMatchObject({ id, action: 'SCORE', offset: 20, fingerprint: 'reviewed' });
    expect(h.submits).toHaveLength(0);
    await h.click('publicationPanel.confirm');
    await h.click('common.retry');
    expect(h.submits).toHaveLength(2);
    expect(h.submits[0]).toMatchObject({ id, fingerprint: 'reviewed', action: 'SCORE', requestId: expect.any(String) });
    expect(h.submits[1]).toEqual(h.submits[0]);
    expect(h.submits[1]).not.toHaveProperty('expectedCreationMarker');
    expect(h.creationReads()).toBe(0);
    expect(h.reads()).toBeGreaterThan(1);
    expect(h.button('publicationPanel.preview.SCORE')).toBeUndefined();
    expect(JSON.stringify(h.cache.extract())).not.toMatch(/Affected row|reviewed/);
  });

  it('discards the preview after losing answer access to an implicit release', async () => {
    const h = await open();
    await h.click('publicationPanel.preview.SCORE');
    h.grants.update(values => values.filter(value => value !== permissions.ViewDetailQuestions));
    await h.settle();
    expect(h.root.textContent).not.toContain('Affected row');
    expect(h.button('publicationPanel.confirm')).toBeUndefined();
    expect(h.button('publicationPanel.preview.SCORE')).toBeUndefined();
    expect(h.submits).toHaveLength(0);
  });
});
