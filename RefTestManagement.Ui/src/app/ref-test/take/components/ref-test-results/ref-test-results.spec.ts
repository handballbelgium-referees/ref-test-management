import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { RefTestResult } from '../../state/ref-test.models';
import { RefTestResults } from './ref-test-results';

describe('RefTestResults', () => {
  const questions = [
    {
      id: 'q1',
      number: '1',
      phrase: { en: 'Question 1' },
      answers: [
        { id: 'a1', number: 'A', phrase: { en: 'Correct answer' }, isCorrect: true },
        { id: 'a2', number: 'B', phrase: { en: 'Wrong answer' }, isCorrect: false },
      ],
    },
  ];

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [provideTranslateService({ fallbackLang: 'en' })],
    });

    const translate = TestBed.inject(TranslateService);
    translate.setTranslation(
      'en',
      {
        scoring: {
          points: 'Points',
          passMark: 'Pass mark',
          passed: 'Passed',
          failed: 'Failed',
          unknown: 'Verdict unavailable because the original rules are unknown.',
          ungraded: 'Ungraded',
        },
        participantPublication: {
          completed: 'Test completed',
          scorePending: 'Score pending',
          scoreUnavailable: 'Score unavailable',
          scoreReleased: 'Score available',
          reviewPending: 'Review pending',
          reviewUnavailable: 'Review unavailable',
          reviewReleased: 'Review available',
          reviewIncomplete: 'Refresh to load answers',
          revisit: 'Use your original invitation link',
          refresh: 'Refresh results',
          refreshing: 'Refreshing',
          refreshFailed: 'Could not refresh results',
        },
        ref_test: {
          results: {
            percentage: 'Percentage',
            question_score: 'Question score',
          },
        },
        ref_tests: {
          detail: {
            correct: 'Correct',
            incorrect: 'Incorrect',
            answers_summary: 'Answers summary',
            answers_selected: '{{selected}} of {{total}} answered',
          },
        },
      },
      true,
    );

    await new Promise<void>((resolve) => {
      translate.use('en').subscribe(() => resolve());
    });
  });

  afterEach(() => TestBed.resetTestingModule());

  async function createComponent(result: RefTestResult = {}) {
    const fixture = TestBed.createComponent(RefTestResults);
    fixture.componentRef.setInput('questions', questions);
    fixture.componentRef.setInput('result', {
      questionScore: 1, questionTotal: 1, answerScore: 2, answerTotal: 2,
      percentage: 100, scoringOutcome: 'PASSED', passingPercentage: 80,
      scoreAvailability: 'RELEASED', reviewAvailability: 'PENDING', ...result,
    });
    fixture.componentRef.setInput('currentLanguage', 'en');
    fixture.componentRef.setInput('selectedAnswerIds', ['a1']);

    await fixture.whenStable();
    return fixture;
  }

  it('shows a receipt and both pending states even if stale scores, selections and sent mail remain', async () => {
    const fixture = await createComponent({ scoreAvailability: 'PENDING', resultsSent: true });
    const host: HTMLElement = fixture.nativeElement;
    expect(host.querySelector('h1')?.textContent).toContain('Test completed');
    expect(host.querySelector('[role="status"]')?.textContent).toContain('Score pending');
    expect(host.textContent).toContain('Review pending');
    expect(host.textContent).toContain('original invitation link');
    expect(host.textContent).not.toMatch(/%|Points|Passed|Failed|Ungraded|Verdict|Pass mark|Question 1|Answers summary/);
    expect(host.querySelector('app-scoring-result, app-question-card, app-answers-summary')).toBeNull();
  });

  it('does not imply a grade or a pending release when availability is missing or unavailable', async () => {
    for (const availability of [undefined, null, 'UNAVAILABLE'] as const) {
      const fixture = await createComponent({ scoreAvailability: availability, reviewAvailability: availability });
      const text = fixture.nativeElement.textContent;
      expect(text).toContain('Score unavailable');
      expect(text).toContain('Review unavailable');
      expect(text).not.toMatch(/pending|%|Passed|Failed|Ungraded|Verdict|Question 1/);
    }
  });

  it('requires a released score even if the review flag claims a release', async () => {
    const fixture = await createComponent({ scoreAvailability: 'PENDING', reviewAvailability: 'RELEASED' });
    expect(fixture.nativeElement.textContent).not.toMatch(/Question 1|Correct answer|Answers summary/);
  });

  it('keeps the released score and offers a retry without exposing answers after a refresh failure', async () => {
    const fixture = await createComponent({ resultsSent: true });
    const host: HTMLElement = fixture.nativeElement;
    const refresh = vi.fn();
    fixture.componentInstance.refreshRequested.subscribe(refresh);
    const button = host.querySelector('button')!;
    expect(button.textContent).toContain('Refresh results');
    expect(button.type).toBe('button');
    button.click();
    expect(refresh).toHaveBeenCalledOnce();
    fixture.componentRef.setInput('refreshing', true);
    await fixture.whenStable();
    expect(button.disabled).toBe(true);
    button.click();
    expect(refresh).toHaveBeenCalledOnce();

    fixture.componentRef.setInput('refreshing', false);
    fixture.componentRef.setInput('refreshFailed', true);
    await fixture.whenStable();
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('Could not refresh results');
    expect(host.textContent).toContain('100%');
    expect(host.textContent).toContain('Review pending');
    expect(host.textContent).not.toMatch(/Question 1|Answers summary/);
    button.click();
    expect(refresh).toHaveBeenCalledTimes(2);
  });

  it('offers refresh instead of rendering a partial review or treating missing keys as wrong', async () => {
    const fixture = await createComponent({ reviewAvailability: 'RELEASED', questionTotal: 2 });
    const host: HTMLElement = fixture.nativeElement;
    expect(host.textContent).toContain('Refresh to load answers');
    expect(host.textContent).not.toContain('Question 1');
    fixture.componentRef.setInput('result', { ...fixture.componentInstance.result(), questionTotal: 1 });
    for (const incomplete of [[], [{ ...questions[0], answers: [{ ...questions[0].answers[0], isCorrect: undefined }] }]]) {
      fixture.componentRef.setInput('questions', incomplete);
      await fixture.whenStable();
      expect(host.querySelector('button')?.textContent).toContain('Refresh results');
      expect(host.textContent).not.toMatch(/Question 1|Incorrect|Answers summary/);
    }
    fixture.componentRef.setInput('questions', questions);
    await fixture.whenStable();
    expect(host.textContent).toContain('Question 1');
    expect(host.textContent).not.toContain('Refresh results');
  });

  it('shows the authorized review independently of mail delivery', async () => {
    const fixture = await createComponent({ reviewAvailability: 'RELEASED', resultsSent: false, sendResultsAutomatically: true });
    const text = fixture.nativeElement.textContent.replace(/\s+/g, ' ').trim();

    expect(text).not.toMatch(/mail|minutes/i);
    expect(text).toContain('Question 1');
    expect(text).toContain('Correct answer');
    expect(text).toContain('Correct');
    expect(text).toContain('Answers summary');
    expect(text).toContain('1 of 1 answered');
  });

  it('retains the historical score without a threshold or a guessed verdict', async () => {
    for (const passingPercentage of [null, -1, 101, Number.NaN]) {
      const fixture = await createComponent({ percentage: 75, scoringOutcome: 'POLICY_UNKNOWN', passingPercentage });
      const text = fixture.nativeElement.textContent;
      expect(text).toContain('75%');
      expect(text).toContain('Verdict unavailable because the original rules are unknown.');
      expect(text).not.toMatch(/Passed|Failed|Pass mark/);
    }
  });

  it('shows a real zero score, zero threshold and awarded pass', async () => {
    const fixture = await createComponent({ percentage: 0, passingPercentage: 0, answerScore: 0, questionScore: 0 });
    const text = fixture.nativeElement.textContent.replace(/\s+/g, ' ');
    expect(text).toContain('Passed');
    expect(text).toContain('Pass mark 0%');
    expect(text).toContain('0/2');
  });

  it('renders signed points separately from the question count', async () => {
    const fixture = await createComponent({
      percentage: -50, scoringOutcome: 'FAILED', passingPercentage: 0, answerScore: -1, questionScore: 0,
    });
    const text = fixture.nativeElement.textContent;
    expect(text).toContain('-50%');
    expect(text).toContain('Failed');
    expect(text).toContain('Points');
    expect(text).toContain('-1/2');
    expect(text).toContain('0/1');
  });

  it('keeps the recorded failure even when the displayed percentage rounds up to the pass mark', async () => {
    const fixture = await createComponent({
      percentage: 79.999, scoringOutcome: 'FAILED', passingPercentage: 80,
      answerScore: 79999, answerTotal: 100000,
    });
    const text = fixture.nativeElement.textContent;
    expect(text).toContain('80%');
    expect(text).toContain('79999/100000');
    expect(text).toContain('Failed');
    expect(text).not.toContain('Passed');
  });

  it('shows an ungraded record without fabricated zero points or a threshold', async () => {
    const fixture = await createComponent({
      percentage: null, scoringOutcome: 'UNGRADED', passingPercentage: null,
      answerScore: null, answerTotal: null, questionScore: null,
    });
    const text = fixture.nativeElement.textContent;
    expect(text).toContain('Ungraded');
    expect(text).not.toMatch(/0%|0\/|Passed|Failed|Pass mark/);
  });
});
