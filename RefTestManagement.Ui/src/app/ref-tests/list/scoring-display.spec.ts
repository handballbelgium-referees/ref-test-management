import { type Binding, outputBinding } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { beforeEach, describe, expect, it, vi } from 'vitest';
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

  function createList(mobile: boolean, bindings: Binding[] = []) {
    const fixture = mobile
      ? TestBed.createComponent(RefTestMobileList, { bindings })
      : TestBed.createComponent(RefTestTable, { bindings });
    const inputs = fixture.componentRef;
    inputs.setInput('visibleColumns', new Set(['score']));
    inputs.setInput('selectedIds', new Set());
    inputs.setInput('allSelected', false);
    inputs.setInput('someSelected', false);
    inputs.setInput('canViewResults', true);
    if (mobile) inputs.setInput('selectedCount', 0);
    else inputs.setInput('filter', TestBed.inject(RefTestFilterState).filter());
    return { fixture, inputs, root: fixture.nativeElement as HTMLElement };
  }

  it('keeps the normal participant column sortable', () => {
    const sort = vi.fn();
    const { fixture, inputs, root } = createList(false, [outputBinding('sortColumn', sort)]);
    inputs.setInput('refTests', [row]);
    inputs.setInput('visibleColumns', new Set(['participant']));
    inputs.setInput('filter', {
      ...TestBed.inject(RefTestFilterState).filter(), sortField: 'email', sortDirection: 'ASC',
    });
    fixture.detectChanges();
    root.querySelector<HTMLButtonElement>('thead th[aria-sort="ascending"] button')!.click();
    expect(sort).toHaveBeenCalledExactlyOnceWith('email');
  });

  for (const mobile of [false, true]) {
    it(`keeps ${mobile ? 'card' : 'row'} selection separate from authorized navigation`, () => {
      const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
      const select = vi.fn();
      const selectAll = vi.fn();
      const { fixture, inputs, root } = createList(mobile, [
        outputBinding('toggleSelection', select), outputBinding('toggleSelectAll', selectAll),
      ]);
      inputs.setInput('refTests', [row]);
      inputs.setInput('showCheckboxes', true);
      inputs.setInput('canNavigate', true);
      fixture.detectChanges();
      const item = () => root.querySelector<HTMLElement>(mobile ? 'app-ref-test-mobile-card' : 'tbody tr')!;
      root.querySelector<HTMLInputElement>('input[type=checkbox]')!.click();
      item().querySelector<HTMLInputElement>('input[type=checkbox]')!.click();
      expect(selectAll).toHaveBeenCalledTimes(1);
      expect(select).toHaveBeenCalledExactlyOnceWith(row.id);
      item().dispatchEvent(new MouseEvent('click', { bubbles: true, ctrlKey: true }));
      expect(navigate).not.toHaveBeenCalled();

      item().click();
      expect(navigate).toHaveBeenCalledExactlyOnceWith(['/ref-tests', row.id]);
      inputs.setInput('canNavigate', false);
      fixture.detectChanges();
      item().click();
      expect(navigate).toHaveBeenCalledTimes(1);
    });

    it(`renders recorded ${mobile ? 'mobile' : 'desktop'} scores and hides them immediately after grant loss`, () => {
      const { fixture, inputs, root } = createList(mobile);
      const render = (values: Partial<RefTestNode>) => {
        inputs.setInput('refTests', [{ ...row, ...values }]);
        fixture.detectChanges();
        return root.textContent;
      };

      render({});
      const score = () => root.querySelector('app-scoring-result')!;
      expect(score().querySelector('details, summary, button, svg, [popover]')).toBeNull();
      expect(score().querySelector('.text-error-700')?.textContent).toContain('75%');
      expect(score().querySelector('.sr-only')?.textContent).toContain('scoring.failed');
      for (const text of ['question_score_short', '1/2', 'answer_score_short', '3/4']) {
        expect(score().textContent).toContain(text);
      }
      expect(score().textContent).not.toMatch(/80%|scoring\.passMark/);

      // Identical displayed percentages and thresholds can have different stored outcomes after rounding.
      render({ scoringOutcome: 'PASSED', scoringPolicy: { passingPercentage: 75 } });
      expect(score().querySelector('.text-success-700')?.textContent).toContain('75%');
      render({ scoringOutcome: 'FAILED', scoringPolicy: { passingPercentage: 75 } });
      expect(score().querySelector('.text-error-700')?.textContent).toContain('75%');
      expect(render({ percentage: -25, answerScore: -1, questionScore: 0 })).toContain('-25%');
      expect(score().textContent).toContain('-1/4');
      expect(score().textContent).toContain('0/2');
      render({ scoringOutcome: 'POLICY_UNKNOWN', scoringPolicy: null, percentage: 0, answerScore: 0 });
      expect(score().querySelector('.text-neutral-700')?.textContent).toContain('0%');
      expect(score().textContent).toContain('0/4');
      expect(score().querySelector('.text-error-700, .text-success-700')).toBeNull();

      for (const missing of [
        { scoringOutcome: 'UNGRADED', status: 'PENDING' } as const,
        { percentage: undefined, scoringOutcome: undefined },
      ]) {
        render(missing);
        expect(score().textContent?.trim()).toBe(mobile ? '' : '-');
      }
      render({});
      inputs.setInput('canViewResults', false);
      fixture.detectChanges();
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
