import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { beforeEach, describe, expect, it } from 'vitest';
import { PerformanceFilters } from './components/filters/performance-filters/performance-filters';
import { RefTestMobileList } from './components/ref-test-mobile-list/ref-test-mobile-list';
import { RefTestTable } from './components/ref-test-table/ref-test-table';
import { RefTestFilterActions } from './services/ref-test-filter-actions';
import { RefTestFilterState } from './services/ref-test-filter-state';
import { RefTestQueryBuilder } from './services/ref-test-query-builder';
import { authorizedListFilter, RefTestNode } from './services/types';

const row: RefTestNode = {
  id: 'attempt', title: null, firstName: '', lastName: '', name: '', email: '', invitationSent: false,
  sendInvitationsAutomatically: false, sendResultsAutomatically: false, status: 'COMPLETED',
  createdAt: '2030-01-01T10:00:00Z', numberOfQuestions: 2, maxTimeInMinutes: 45,
  scheduledAt: null, schedule: null, startedAt: null, completedAt: null,
  percentage: 75, scoringPolicy: { passingPercentage: 80 }, scoringOutcome: 'FAILED',
  questionScore: 1, questionTotal: 2, answerScore: 3, answerTotal: 4,
};

describe('Staff scoring display', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [RefTestMobileList, RefTestTable, PerformanceFilters],
      providers: [provideRouter([]), provideTranslateService({ fallbackLang: 'en' })],
    });
    TestBed.inject(TranslateService).use('en');
  });

  for (const mobile of [false, true]) {
    it(`renders recorded ${mobile ? 'mobile' : 'desktop'} scores and hides them immediately after grant loss`, () => {
      const fixture = mobile ? TestBed.createComponent(RefTestMobileList) : TestBed.createComponent(RefTestTable);
      const root = fixture.nativeElement as HTMLElement;
      const inputs = fixture.componentRef;
      inputs.setInput('visibleColumns', new Set(['score']));
      inputs.setInput('selectedIds', new Set());
      inputs.setInput('allSelected', false);
      inputs.setInput('someSelected', false);
      inputs.setInput('canViewResults', true);
      if (mobile) inputs.setInput('selectedCount', 0);
      else inputs.setInput('filter', TestBed.inject(RefTestFilterState).filter());
      const render = (values: Partial<RefTestNode>) => {
        inputs.setInput('refTests', [{ ...row, ...values }]);
        fixture.detectChanges();
        return root.textContent;
      };

      expect(render({})).toContain('scoring.failed');
      const details = root.querySelector<HTMLDetailsElement>('app-scoring-result details')!;
      expect(details.open).toBe(false);
      const summary = details.querySelector('summary')!;
      expect(summary.textContent).toContain('75%');
      expect(summary.textContent).not.toContain('3/4');
      summary.click();
      expect(details.open).toBe(true);
      for (const text of ['75%', 'scoring.points', '3/4', '1/2']) expect(root.textContent).toContain(text);
      expect(details.textContent).not.toMatch(/80%|scoring\.passMark/);
      expect(root.querySelector('[popover]')).toBeNull();
      expect(render({ scoringOutcome: 'PASSED', scoringPolicy: { passingPercentage: 75 } })).toContain('scoring.passed');
      expect(render({ percentage: -25, answerScore: -1, questionScore: 0 })).toContain('-25%');
      expect(root.textContent).toContain('-1/4');
      expect(root.textContent).toContain('0/2');
      expect(render({ scoringOutcome: 'POLICY_UNKNOWN', scoringPolicy: null, percentage: 0, answerScore: 0 }))
        .toContain('scoring.unknown');
      expect(root.textContent).toContain('0%');
      expect(root.textContent).toContain('0/4');
      expect(root.textContent).not.toContain('scoring.passMark');
      expect(render({ scoringOutcome: 'UNGRADED', status: 'PENDING' })).toContain('scoring.ungraded');
      expect(root.textContent).not.toMatch(/75%|3\/4|1\/2/);
      expect(render({ percentage: undefined, scoringOutcome: undefined })).toContain('scoring.loadingResult');
      render({});
      inputs.setInput('canViewResults', false);
      fixture.detectChanges();
      expect(root.textContent).toContain('scoring.denied');
      expect(root.textContent).not.toMatch(/75%|80%|3\/4|1\/2|scoring.failed/);
    });
  }

  it('keeps negative points, zero bounds and the independent numeric band when editing filters', () => {
    const fixture = TestBed.createComponent(PerformanceFilters);
    const root = fixture.nativeElement as HTMLElement;
    const state = TestBed.inject(RefTestFilterState);
    const actions = TestBed.inject(RefTestFilterActions);
    const builder = TestBed.inject(RefTestQueryBuilder);
    const filled = { minQuestionScore: 0, minAnswerScore: -2, maxAnswerScore: 0, percentageRange: 'low' } as const;
    actions.setPerformanceFilters(filled);
    fixture.componentRef.setInput('canViewResults', true);
    for (const [key, value] of Object.entries(filled)) fixture.componentRef.setInput(key, value);
    fixture.detectChanges();
    const minPoints = root.querySelector<HTMLInputElement>('#min-answer-score')!;
    expect(minPoints.value).toBe('-2');
    expect(minPoints.validity.rangeUnderflow).toBe(false);
    expect(root.querySelector<HTMLInputElement>('#max-answer-score')?.value).toBe('0');
    expect(root.querySelector<HTMLInputElement>('#min-question-score')?.value).toBe('0');
    const change = (element: HTMLInputElement | HTMLSelectElement, value: string) => {
      element.value = value;
      element.dispatchEvent(new Event(element.tagName === 'SELECT' ? 'change' : 'input'));
    };
    fixture.componentInstance['performanceChange'].subscribe(update => actions.setPerformanceFilters(update));
    change(minPoints, '-3');
    expect(builder.buildWhereFilter(state.filter())).toEqual({
      answerScore: { gte: -3, lte: 0 }, questionScore: { gte: 0 }, percentage: { lt: 50 },
    });
    const band = root.querySelector<HTMLSelectElement>('#percentage-range')!;
    change(band, 'medium');
    expect(builder.buildWhereFilter(state.filter())?.percentage).toEqual({ gte: 50, lt: 75 });
    change(band, 'high');
    expect(builder.buildWhereFilter(state.filter())?.percentage).toEqual({ gte: 75 });
    change(band, '');
    expect(builder.buildWhereFilter(state.filter())?.percentage).toBeUndefined();
    fixture.componentRef.setInput('canViewResults', false);
    fixture.detectChanges();
    expect(root.querySelector('#percentage-range, #min-answer-score, #min-question-score')).toBeNull();
    expect(root.querySelector('#min-questions')).not.toBeNull();
  });

  it('removes restricted sorts, filters and cursors together without discarding ordinary filters', () => {
    const state = TestBed.inject(RefTestFilterState);
    state.updateFilter({
      status: 'COMPLETED', minQuestions: 2, minQuestionScore: 0, maxAnswerScore: -1,
      percentageRange: 'high', resultsSent: false, isAnonymized: true, language: 'en',
      sortField: 'percentage', sortDirection: 'ASC', pagingInfo: { first: 20, after: 'cursor' },
    });
    const before = state.filter();
    expect(authorizedListFilter(before, true)).toBe(before);
    state.clearResultFilters();
    expect(state.filter()).toEqual({
      status: 'COMPLETED', minQuestions: 2, searchTerm: '', sortField: 'completedAt',
      sortDirection: 'DESC', pagingInfo: { first: 20 },
    });
    expect(authorizedListFilter(before, false)).toEqual(state.filter());
    expect(authorizedListFilter(state.filter(), false)).toBe(state.filter());
  });
});
