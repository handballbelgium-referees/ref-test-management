import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { beforeEach, describe, expect, it } from 'vitest';
import { ScoresCard } from './scores-card';

const policy = {
  passingPercentage: 80, correct: 1, inCorrect: -1, notAnswered: 0, negativeScore: true,
  penalizeGuessingStrategy: false, origin: 'OVERRIDE', version: 1, frozenAtUtc: '2030-01-02T03:04:05Z',
} as const;
const grade = {
  questionScore: 1, questionTotal: 2, answerScore: 3, answerTotal: 4, percentage: 75,
  scoringOutcome: 'FAILED', scoringPolicy: policy,
} as const;

describe('ScoresCard', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [ScoresCard],
      providers: [provideTranslateService({ fallbackLang: 'en' })],
    });
    TestBed.inject(TranslateService).use('en');
  });

  function render() {
    const fixture = TestBed.createComponent(ScoresCard);
    const root = fixture.nativeElement as HTMLElement;
    fixture.componentRef.setInput('refTest', grade);
    fixture.componentRef.setInput('allowed', true);
    fixture.detectChanges();
    return { fixture, root };
  }

  it('shows the recorded outcome, points, fully correct count and saved rules without a default query', () => {
    const { fixture, root } = render();
    const opener = root.querySelector<HTMLButtonElement>('button[popovertarget]:not([popovertargetaction])')!;
    const rules = root.querySelector<HTMLElement>('section[popover="auto"]')!;
    expect(opener.getAttribute('aria-label')).toBe('scoring.title');
    expect(opener.querySelector('svg[aria-hidden="true"] circle')).not.toBeNull();
    expect(opener.getAttribute('popovertarget')).toBe(rules.id);
    expect(rules.querySelector('button[popovertargetaction="hide"]')?.getAttribute('popovertarget')).toBe(rules.id);
    expect(rules.textContent).toContain('scoring.passMark');
    expect(rules.textContent).toContain('80%');
    expect(root.querySelector('app-scoring-result')?.textContent).not.toContain('80%');
    for (const text of ['75%', 'scoring.failed', '80%', 'scoring.points', '3/4', '1/2', 'scoring.override',
      'scoring.correct', '+1', 'scoring.wrong', '-1', 'scoring.missed', 'scoring.negative', 'scoring.selectAll',
      'scoring.yes', 'scoring.no']) {
      expect(root.textContent).toContain(text);
    }
    expect(root.textContent).not.toContain('scoring.inherited');
    fixture.componentRef.setInput('allowed', false);
    fixture.detectChanges();
    expect(root.textContent).toContain('scoring.denied');
    expect(root.querySelector('dl,section,button[popovertarget]')).toBeNull();
    expect(root.textContent).not.toMatch(/75%|80%|3\/4|scoring.failed/);
  });

  it('clamps only decorative widths for a signed result and shows a genuine zero pass mark', () => {
    const { fixture, root } = render();
    fixture.componentRef.setInput('refTest', {
      ...grade, scoringPolicy: { ...policy, passingPercentage: 0 }, answerScore: -1,
      questionScore: 0, percentage: -25,
    });
    fixture.detectChanges();
    expect(root.textContent).toContain('-25%');
    expect(root.textContent).toContain('-1/4');
    expect(root.textContent).toContain('0/2');
    expect(root.textContent).toContain('0%');
    expect(root.textContent).toContain('scoring.failed');
    const bars = root.querySelectorAll<HTMLElement>('[aria-hidden="true"] > div[style]');
    expect(Array.from(bars, bar => bar.style.width)).toEqual(['0%', '0%', '0%']);
  });

  it('retains a historical zero but never borrows a session or current threshold', () => {
    const { fixture, root } = render();
    fixture.componentRef.setInput('refTest', {
      ...grade, percentage: 0, answerScore: 0, scoringOutcome: 'POLICY_UNKNOWN', scoringPolicy: null,
    });
    fixture.detectChanges();
    expect(root.textContent).toContain('scoring.unknown');
    expect(root.textContent).toContain('0%');
    expect(root.textContent).toContain('0/4');
    expect(root.querySelector('[popover],button[popovertarget]')).toBeNull();
    expect(root.textContent).not.toMatch(/scoring\.(failed|passed|passMark|title)/);
  });

  it('removes old results on reset and keeps the frozen marking rules available for review', () => {
    const { fixture, root } = render();
    fixture.componentRef.setInput('refTest', {
      ...grade, scoringOutcome: 'UNGRADED', scoringPolicy: { ...policy, origin: 'UPGRADE' },
    });
    fixture.detectChanges();
    expect(root.textContent).toContain('scoring.ungraded');
    expect(root.textContent).toContain('scoring.upgrade');
    expect(root.textContent).toContain('80%');
    expect(root.textContent).not.toMatch(/75%|3\/4|1\/2|scoring.failed/);
  });
});
