import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { describe, expect, it } from 'vitest';
import { formatScorePercentage, scoringResult, ScoringResult } from './scoring-result';

describe('Recorded scoring result', () => {
  it('uses the decision even on a rounded near miss and keeps zero thresholds', () => {
    const score = { percentage: 75, scoringOutcome: 'FAILED' as const, passingPercentage: 75 };
    expect(scoringResult(score)).toMatchObject({ passed: false, key: 'scoring.failed', threshold: 75 });
    expect(scoringResult({ ...score, percentage: -25, passingPercentage: 0 })).toMatchObject({
      passed: false, threshold: 0, percentage: -25, progress: 0,
    });
    expect(scoringResult({ percentage: 0, scoringPolicy: { passingPercentage: 0 }, scoringOutcome: 'PASSED' }))
      .toMatchObject({ threshold: 0, percentage: 0, passed: true });
  });

  it('does not infer a verdict from a historical score or expose a stale result', () => {
    const saved = { percentage: 0, scoringPolicy: { passingPercentage: 80 } };
    expect(scoringResult(saved)).toMatchObject({ state: 'POLICY_UNKNOWN', percentage: 0, threshold: null });
    expect(scoringResult({ ...saved, scoringOutcome: 'UNGRADED' })).toMatchObject({
      state: 'UNGRADED', percentage: null, threshold: null, passed: null,
    });
    expect(scoringResult(null).state).toBe('LOADING');
    expect(scoringResult({ ...saved, scoringOutcome: 'FAILED' }, false))
      .toMatchObject({ state: 'DENIED', percentage: null, threshold: null, passed: null });
  });

  it.each(['en', 'fr', 'nl', 'de'])('formats signed points and marks in %s', lang => {
    expect(formatScorePercentage(-12.5, lang).replace(/\s/g, ''))
      .toBe(lang === 'en' ? '-12.5%' : '-12,5%');
  });

  it.each(['table', 'mobile'])('uses only the saved outcome for the static %s percentage', presentation => {
    TestBed.configureTestingModule({ imports: [ScoringResult], providers: [provideTranslateService()] });
    const fixture = TestBed.createComponent(ScoringResult);
    fixture.componentRef.setInput('presentation', presentation);
    const root: HTMLElement = fixture.nativeElement;
    for (const [outcome, color] of [
      ['PASSED', 'text-success-700'], ['FAILED', 'text-error-700'], ['POLICY_UNKNOWN', 'text-neutral-700'],
    ]) {
      fixture.componentRef.setInput('result', { percentage: 75, scoringOutcome: outcome, passingPercentage: 75 });
      fixture.detectChanges();
      expect(root.querySelector('.' + color)?.textContent?.trim()).toBe('75%');
      expect(root.querySelector('details, summary, button, svg')).toBeNull();
      expect(root.querySelector('.sr-only')).not.toBeNull();
    }
  });

  it.each(['table', 'mobile'])('shows available counts and only authorized ungraded states in %s', presentation => {
    TestBed.configureTestingModule({ imports: [ScoringResult], providers: [provideTranslateService()] });
    const fixture = TestBed.createComponent(ScoringResult);
    const root: HTMLElement = fixture.nativeElement;
    const inputs = fixture.componentRef;
    inputs.setInput('presentation', presentation);
    inputs.setInput('showUngraded', true);
    const result = { percentage: -12.5, scoringOutcome: 'FAILED', questionScore: 0, answerScore: -1, answerTotal: 8 };
    inputs.setInput('result', result);
    fixture.detectChanges();
    expect(root.textContent).toContain('question_score_short: 0');
    expect(root.textContent).not.toContain('0/');
    expect(root.textContent).toContain('answer_score_short: -1/8');

    inputs.setInput('result', { ...result, scoringOutcome: 'UNGRADED' });
    fixture.detectChanges();
    expect(root.hidden).toBe(false);
    expect(root.textContent?.trim()).toBe('examDetail.notGraded');

    inputs.setInput('allowed', false);
    fixture.detectChanges();
    expect(root.hidden).toBe(presentation === 'mobile');
    expect(root.textContent?.trim()).toBe(presentation === 'mobile' ? '' : '-');
  });

  it('removes all protected content immediately on grant loss', () => {
    TestBed.configureTestingModule({ imports: [ScoringResult], providers: [provideTranslateService()] });
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('en', { scoring: { passed: 'Passed', denied: 'Hidden' } });
    translate.use('en');
    const fixture = TestBed.createComponent(ScoringResult);
    fixture.componentRef.setInput('result', { percentage: 75, scoringOutcome: 'PASSED', passingPercentage: 70 });
    fixture.detectChanges();
    const root: HTMLElement = fixture.nativeElement;
    expect(root.textContent).toContain('Passed');
    expect(root.textContent).not.toContain('70%');
    fixture.componentRef.setInput('showThreshold', true);
    fixture.detectChanges();
    expect(root.textContent).toContain('70%');
    expect(root.querySelector('svg[aria-hidden=true]')).not.toBeNull();
    fixture.componentRef.setInput('allowed', false);
    fixture.detectChanges();
    expect(root.textContent?.trim()).toBe('Hidden');
  });
});
