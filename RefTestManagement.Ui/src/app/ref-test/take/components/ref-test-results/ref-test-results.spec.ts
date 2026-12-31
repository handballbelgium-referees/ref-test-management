import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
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
        ref_test: {
          results: {
            title: 'Results',
            subtitle: 'Subtitle',
            percentage: 'Percentage',
            question_score: 'Question score',
            email_info_shortly: 'Mail will be sent shortly',
            email_info: 'Mail will be sent in {{minutes}} minutes',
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

  function createComponent(result: RefTestResult = {}) {
    const fixture = TestBed.createComponent(RefTestResults);
    fixture.componentRef.setInput('questions', questions);
    fixture.componentRef.setInput('result', {
      questionScore: 1, questionTotal: 1, answerScore: 2, answerTotal: 2,
      percentage: 100, scoringOutcome: 'PASSED', passingPercentage: 80,
      sendResultsAutomatically: true, resultsSent: false, ...result,
    });
    fixture.componentRef.setInput('emailDelayMinutes', 5);
    fixture.componentRef.setInput('currentLanguage', 'en');
    fixture.componentRef.setInput('selectedAnswerIds', ['a1']);

    fixture.detectChanges();
    return fixture;
  }

  it('shows the pending email banner only while the results mail has not been sent yet', () => {
    const pendingFixture = createComponent({ resultsSent: false });
    expect(pendingFixture.nativeElement.textContent).toContain('Mail will be sent in 5 minutes');

    const sentFixture = createComponent({ resultsSent: true });
    expect(sentFixture.nativeElement.textContent).not.toContain('Mail will be sent in 5 minutes');
  });

  it('shows the answer review only after the results mail has been sent', () => {
    const pendingFixture = createComponent({ resultsSent: false });
    expect(pendingFixture.nativeElement.textContent).not.toContain('Question 1');
    expect(pendingFixture.nativeElement.textContent).not.toContain('Answers summary');

    const sentFixture = createComponent({ resultsSent: true });
    const text = sentFixture.nativeElement.textContent.replace(/\s+/g, ' ').trim();

    expect(text).toContain('Question 1');
    expect(text).toContain('Correct answer');
    expect(text).toContain('Correct');
    expect(text).toContain('Answers summary');
    expect(text).toContain('1 of 1 answered');
  });

  it('retains the historical score without a threshold or a guessed verdict', () => {
    for (const passingPercentage of [null, -1, 101, Number.NaN]) {
      const fixture = createComponent({ percentage: 75, scoringOutcome: 'POLICY_UNKNOWN', passingPercentage });
      const text = fixture.nativeElement.textContent;
      expect(text).toContain('75%');
      expect(text).toContain('Verdict unavailable because the original rules are unknown.');
      expect(text).not.toMatch(/Passed|Failed|Pass mark/);
    }
  });

  it('shows a real zero score, zero threshold and awarded pass', () => {
    const fixture = createComponent({ percentage: 0, passingPercentage: 0, answerScore: 0, questionScore: 0 });
    const text = fixture.nativeElement.textContent.replace(/\s+/g, ' ');
    expect(text).toContain('Passed');
    expect(text).toContain('Pass mark 0%');
    expect(text).toContain('0/2');
  });

  it('renders signed points separately from the question count', () => {
    const fixture = createComponent({
      percentage: -50, scoringOutcome: 'FAILED', passingPercentage: 0, answerScore: -1, questionScore: 0,
    });
    const text = fixture.nativeElement.textContent;
    expect(text).toContain('-50%');
    expect(text).toContain('Failed');
    expect(text).toContain('Points');
    expect(text).toContain('-1/2');
    expect(text).toContain('0/1');
  });

  it('keeps the recorded failure even when the displayed percentage rounds up to the pass mark', () => {
    const fixture = createComponent({
      percentage: 79.999, scoringOutcome: 'FAILED', passingPercentage: 80,
      answerScore: 79999, answerTotal: 100000,
    });
    const text = fixture.nativeElement.textContent;
    expect(text).toContain('80%');
    expect(text).toContain('79999/100000');
    expect(text).toContain('Failed');
    expect(text).not.toContain('Passed');
  });

  it('shows an ungraded record without fabricated zero points or a threshold', () => {
    const fixture = createComponent({
      percentage: null, scoringOutcome: 'UNGRADED', passingPercentage: null,
      answerScore: null, answerTotal: null, questionScore: null,
    });
    const text = fixture.nativeElement.textContent;
    expect(text).toContain('Ungraded');
    expect(text).not.toMatch(/0%|0\/|Passed|Failed|Pass mark/);
  });
});
