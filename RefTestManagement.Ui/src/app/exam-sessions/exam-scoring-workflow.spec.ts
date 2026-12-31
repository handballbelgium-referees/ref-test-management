import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { ApolloLink } from '@apollo/client';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { provideApollo } from 'apollo-angular';
import { GraphQLError } from 'graphql';
import { firstValueFrom, NEVER, of } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import type { CreateExamSessionInput, GetExamCreationDefaultsQuery } from '../../../graphql/generated';
import { createAppApolloCache } from '../app.config';
import { routes } from '../app.routes';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';

const original: GetExamCreationDefaultsQuery['examCreationDefaults']['scoring'] = {
  passingPercentage: 70, correct: 1, inCorrect: -1, notAnswered: 0,
  negativeScore: false, penalizeGuessingStrategy: true,
};
const grant = Permissions.RefTests.ConfigureScoring;
const sessionId = '10000000-0000-0000-0000-000000000001';
const entryId = '20000000-0000-0000-0000-000000000002';

// The transport returns a recorded decision, never a comparison against the live configuration.
function completedSession(input: CreateExamSessionInput, scoringOutcome: 'PASSED' | 'FAILED') {
  const createdAtUtc = '2026-01-03T08:30:00Z';
  const schedule = {
    mode: 'AS_SOON_AS_ELIGIBLE', invitationAtUtc: null, timeZoneId: 'UTC',
    opensAtUtc: createdAtUtc, startBeforeUtc: '2026-01-04T09:31:07Z', validitySeconds: 90067,
  };
  const scoringPolicy = {
    ...input.expectedScoringDefaults, ...input.scoringOverride, frozenAtUtc: createdAtUtc,
    origin: input.scoringOverride ? 'OVERRIDE' : 'DEPLOYMENT', version: 1,
  };
  return {
    __typename: 'ExamSession', id: sessionId, name: input.name, title: 'Winter',
    createdAtUtc, rosterLockedAtUtc: createdAtUtc, version: 2,
    publication: null,
    settings: {
      scoringPolicy, schedule, scheduledAt: null, selection: input.selection,
      numberOfQuestions: input.numberOfQuestions, maxTimeInMinutes: input.maxTimeInMinutes,
      sendAutomatedInvitations: input.sendAutomatedInvitations, sendAutomatedResults: input.sendAutomatedResults,
    },
    roster: {
      __typename: 'ExamSessionRosterConnection', totalCount: 1, pageInfo: { hasNextPage: false, endCursor: null },
      summary: {
        confirmedCount: 1, rosterCount: 1, completed: 1, gradedCount: 1, meanPercentage: 75,
        removedCount: 0, excludedCount: 0, uncreatedCount: 0, deliveredCount: 1, pendingApproval: 0,
        rejected: 0, pending: 0, inProgress: 0, expired: 0, withdrawnCount: 0, anonymizedCount: 0,
      },
      nodes: [{
        __typename: 'ExamSessionRosterEntry', id: entryId, position: 1, submittedAtUtc: createdAtUtc,
        version: 1, excluded: false, status: 'COMPLETED', failure: null, retryExpiresAtUtc: null,
        retryBlockedUntilUtc: null, refTestId: 'attempt', invitationSent: true, isScheduleOverride: false,
        name: 'First Row', email: 'first@example.invalid', schedule, scoringOutcome,
        passingPercentage: scoringPolicy.passingPercentage, questionScore: 1, answerScore: 3, answerTotal: 4, percentage: 75,
      }],
    },
  };
}

/** Exercise the actual creation route and Apollo error handling, including responses with no receipt. */
async function open(partial = false, outcome?: 'PASSED' | 'FAILED') {
  const permissions = signal<string[]>([...ExamSessionAccess.create, grant]);
  if (outcome) permissions.update(list => [...list, Permissions.RefTests.ViewDetail]);
  const refresh = vi.fn();
  const requests: CreateExamSessionInput[] = [];
  const server = { reads: 0, defaults: original, rejection: '', marker: 'first', validitySeconds: 90067 };
  const link = new ApolloLink(({ operationName, variables }) => {
    if (operationName === 'ExamSessionsInvalidated') return NEVER;
    if (operationName === 'GetExamCreationDefaults') {
      expect(variables['inSession']).toBe(true);
      server.reads++;
      return of({ data: { examCreationDefaults: {
        marker: server.marker, validitySeconds: server.validitySeconds,
        scoring: partial && server.reads === 1 ? { passingPercentage: 70 } : server.defaults,
        publication: {
          score: 'IMMEDIATE', review: 'SESSION_CLOSE', revision: 1,
          scoreModes: ['IMMEDIATE', 'MANUAL', 'SESSION_CLOSE'], reviewModes: ['MANUAL', 'SESSION_CLOSE'],
        },
      } } });
    }
    if (outcome && operationName === 'GetExamSessionResults' && variables['id'] === sessionId) {
      return of({ data: { examSession: completedSession(requests[0], outcome) } });
    }
    if (operationName !== 'CreateExamSession') throw new Error('Unexpected request in the scoring workflow.');
    requests.push(variables['input'] as CreateExamSessionInput);
    if (outcome) {
      server.defaults = { ...original, passingPercentage: 90 };
      return of({ data: { createExamSession: { examSessionReceipt: {
        __typename: 'ExamSessionReceipt', sessionId, version: 1, accepted: 1, failed: 0, replayed: false,
        rows: [{ rowKey: requests[0].rows[0].rowKey, entryId, failure: null }],
      } } } });
    }
    if (!server.rejection) return of({ data: { createExamSession: { examSessionReceipt: null } } });
    return of({ errors: [new GraphQLError('Untrusted response', { extensions: { code: server.rejection } })] });
  });
  const cache = createAppApolloCache();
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
        permissions, refresh, hasPermission: (key: string) => permissions().includes(key),
      } },
    ],
  });
  const translate = TestBed.inject(TranslateService);
  translate.setTranslation('en', {});
  await firstValueFrom(translate.use('en'));
  const harness = await RouterTestingHarness.create('/exam-sessions/create');
  const settle = () => harness.fixture.whenStable();
  await settle();
  const root = harness.fixture.nativeElement as HTMLElement;
  const button = (key: string) => [...root.querySelectorAll('button')].find(item => item.textContent.trim() === key);
  async function click(key: string) {
    const target = button(key);
    expect(target?.disabled, key).toBe(false);
    target!.click();
    await settle();
  }
  function type(selector: string, value: string) {
    const field = root.querySelector<HTMLInputElement>(selector)!;
    field.value = value;
    field.dispatchEvent(new Event('input'));
  }
  type('#session-name', 'Morning');
  type('#session-title', 'Winter');
  type('#firstName-0', 'First');
  type('#lastName-0', 'Row');
  type('#email-0', 'first@example.invalid');
  await settle();
  async function review(custom = false, threshold = 0) {
    if (custom) {
      root.querySelector<HTMLInputElement>('input[name=scoringCustom]')!.click();
      await settle();
      type('input[name=passingPercentage]', String(threshold));
      await settle();
    }
    await click('examReview.heading');
    const panel = root.querySelector('app-exam-session-review')!;
    expect(panel.textContent).toContain('examReview.approval');
    expect(panel.querySelector('app-scoring-settings')?.textContent).toContain('scoring.freeze');
    expect(panel.querySelector('app-scoring-settings input')).toBeNull();
  }
  return { root, click, review, settle, permissions, refresh, requests, server, button, harness };
}

describe('Exam session scoring through the creation route', () => {
  it.each([
    [70, 'PASSED', 'scoring.passed'],
    [75, 'PASSED', 'scoring.passed'],
    [80, 'FAILED', 'scoring.failed'],
  ] as const)('colors the static 3/4 result at a %i%% pass mark after defaults change', async (mark, outcome, key) => {
    const { root, review, click, requests, server, harness } = await open(false, outcome);
    await review(mark !== original.passingPercentage, mark);
    expect(root.querySelector('app-exam-session-review app-scoring-settings')?.textContent).toContain(mark + '%');
    await click('examReview.confirm');
    expect(requests[0].expectedScoringDefaults).toEqual(original);
    expect(requests[0].scoringOverride?.passingPercentage ?? original.passingPercentage).toBe(mark);
    expect(server.reads).toBe(1);

    const result = root.querySelector('app-ref-test-table tbody app-scoring-result')!;
    expect(result.querySelector('details, summary, button, svg')).toBeNull();
    expect(result.querySelector('.text-base')?.textContent).toContain('75%');
    expect(result.querySelector('.text-base')?.classList.contains(outcome === 'PASSED' ? 'text-success-700' : 'text-error-700')).toBe(true);
    expect(result.querySelector('.sr-only')?.textContent).toContain(key);
    expect(result.textContent).not.toContain('scoring.passMark');
    const settings = root.querySelector('app-scoring-settings')!;
    expect(settings.closest('details')?.open).toBe(false);
    expect(settings.textContent).toContain(mark + '%');
    expect(result.textContent).toContain('3/4');
    expect(result.textContent).not.toContain('90%');

    await harness.navigateByUrl('/exam-sessions/create');
    // The routed form renders before its fresh Apollo configuration response arrives.
    await vi.waitFor(() => {
      const settings = harness.routeNativeElement?.querySelector('app-scoring-settings');
      expect(settings?.textContent).toContain('90%');
    });
    expect(server.reads).toBe(2);
  });

  it('requires all six defaults and retries a partial response without losing the roster', async () => {
    const { root, button, click, review, server, requests } = await open(true);
    expect(root.textContent).toContain('scoring.unavailable');
    expect(button('examReview.heading')?.disabled).toBe(true);
    await click('scoring.retry');
    await review();
    expect(server.reads).toBe(2);
    expect(root.querySelector('app-exam-session-review')?.textContent).toContain('First');
    expect(requests).toHaveLength(0);
  });

  it.each([
    ['REFTEST_SCORING_STALE', false, 'scoring.stale'],
    ['REFTEST_SCORING_STALE', true, 'scoring.stale'],
    ['CREATION_DEFAULTS_STALE', true, 'creationDefaults.changed'],
    ['SETTINGS_UNAVAILABLE', false, 'creationDefaults.unavailable'],
  ] as const)('requires fresh review after %s, custom = %s', async (rejection, custom, notice) => {
    const { root, click, review, requests, server } = await open();
    await review(custom);
    server.defaults = { ...original, passingPercentage: 90 };
    server.marker = 'second';
    server.validitySeconds = 172809;
    server.rejection = rejection;
    await click('examReview.confirm');
    expect(requests).toHaveLength(1);
    expect(requests[0].expectedScoringDefaults).toEqual(original);
    expect(requests[0].expectedCreationMarker).toBe('first');
    expect(requests[0].schedule?.validity).toBe('PT90067S');
    expect(server.reads).toBe(2);
    expect(root.querySelector('app-exam-session-review')).toBeNull();
    expect(root.textContent).not.toContain('Untrusted response');
    expect(document.activeElement?.textContent).toContain(notice);
    expect(root.querySelector<HTMLInputElement>('#firstName-0')?.value).toBe('First');
    server.rejection = 'REFTEST_SCORING_INVALID';
    await click('examReview.heading');
    expect(requests).toHaveLength(1);
    await click('examReview.confirm');
    expect(requests[1].requestId).not.toBe(requests[0].requestId);
    expect(requests[1].expectedScoringDefaults).toEqual(server.defaults);
    expect(requests[1].expectedCreationMarker).toBe('second');
    expect(requests[1].schedule?.validity).toBe('PT172809S');
    for (const request of requests) {
      if (custom) {
        expect(request.scoringOverride).toEqual({
          passingPercentage: 0, inCorrect: -1, notAnswered: 0, negativeScore: false, penalizeGuessingStrategy: true,
        });
      } else {
        expect(request).not.toHaveProperty('scoringOverride');
      }
    }
    expect(root.textContent).toContain('scoring.invalid');
  });

  it.each(['poll', 'live'])('keeps the roster and drops the reviewed override on %s denial', async cause => {
    const { root, click, review, requests, server, permissions, settle, refresh } = await open();
    await review(true);
    if (cause === 'poll') {
      permissions.update(list => list.filter(p => p !== grant));
      await settle();
    } else {
      server.rejection = 'REFTEST_SCORING_FORBIDDEN';
      await click('examReview.confirm');
      expect(refresh).toHaveBeenCalledOnce();
    }
    expect(root.textContent).toContain('scoring.forbidden');
    expect(root.querySelector('input[name=scoringCustom], app-exam-session-review')).toBeNull();
    expect(root.querySelector<HTMLInputElement>('#firstName-0')?.value).toBe('First');
    expect(requests).toHaveLength(cause === 'poll' ? 0 : 1);
    await review();
    expect(root.querySelector('app-scoring-settings')?.textContent).toContain('70%');
  });

  it('replays the exact confirmed request after an ambiguous response, even when defaults change', async () => {
    const { root, click, review, server, requests, button } = await open();
    await review(true);
    await click('examReview.confirm');
    expect(root.textContent).toContain('examReview.uncertain');
    expect(button('examReview.back')?.disabled).toBe(true);
    server.defaults = { ...original, passingPercentage: 90 };
    server.marker = 'changed-after-submission';
    server.validitySeconds = 172809;
    await click('common.retry');
    expect(server.reads).toBe(1);
    expect(requests).toHaveLength(2);
    expect(requests[1]).toEqual(requests[0]);
    expect(requests[1].scoringOverride?.passingPercentage).toBe(0);
    expect(requests[1].expectedScoringDefaults).toEqual(original);
    expect(requests[1].expectedCreationMarker).toBe('first');
    expect(requests[1].schedule?.validity).toBe('PT90067S');
  });
});
