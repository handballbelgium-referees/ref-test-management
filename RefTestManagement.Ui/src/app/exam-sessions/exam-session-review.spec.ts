import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import {
  duplicateMailboxes,
  ExamSessionReview,
  SessionReview,
  validParticipant,
} from './exam-session-review';

describe('ExamSessionReview', () => {
  function render() {
    TestBed.configureTestingModule({
      imports: [ExamSessionReview],
      providers: [provideTranslateService({ fallbackLang: 'en' })],
    });
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('en', { examReview: { roster: 'Participants ({{count}})' } });
    translate.use('en');
    const fixture = TestBed.createComponent(ExamSessionReview);
    const rows = [
      { rowKey: 'b', firstName: 'First', lastName: 'Row', email: 'shared@example.test' },
      { rowKey: 'a', firstName: 'Second', lastName: 'Row', email: 'SHARED@example.test' },
    ];
    const draft: SessionReview = {
      input: {
        name: 'Evening', requestId: 'request', title: { id: 'existing' }, rows,
        selection: 'FIXED', specificQuestionNumbers: ['2.1', '1.4'], numberOfQuestions: 2,
        maxTimeInMinutes: 45, sendAutomatedInvitations: true, sendAutomatedResults: false,
        scheduledAt: new Date(2030, 0, 3, 11, 25).toISOString(),
      },
      titleName: 'Training', canConfirm: true, validSettings: true, invalidRows: [false, false],
      duplicates: duplicateMailboxes(rows),
    };
    fixture.componentRef.setInput('draft', draft);
    fixture.componentRef.setInput('requiresApproval', false);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    const buttons = element.querySelectorAll('button');
    return { fixture, element, buttons, draft };
  }

  it('displays settings in local time and flags both shared mailboxes without merging or reordering', () => {
    const { fixture, element, buttons, draft } = render();
    expect(element.querySelector('#review-heading')?.getAttribute('aria-describedby')).toBe('review-session-name');
    expect(element.querySelector('#review-session-name')?.textContent).toContain(draft.input.name);
    expect(element.querySelector('time')?.dateTime).toBe(draft.input.scheduledAt);
    expect(element.querySelector('#review-roster')?.textContent).toContain('Participants (2)');
    expect(Array.from(buttons, (button) => button.textContent?.trim())).toEqual([
      'examReview.back', 'common.cancel', 'examReview.confirm',
    ]);
    const rows = element.querySelectorAll('li');
    expect(rows.length).toBe(2);
    expect(rows[0].textContent).toContain('First Row');
    expect(rows[1].textContent).toContain('Second Row');
    for (const row of rows) expect(row.textContent).toContain('examReview.duplicate');
    for (const text of ['Training', '45', '2.1, 1.4', '11:25', 'examReview.direct', 'examReview.lock']) {
      expect(element.textContent).toContain(text);
    }
    const confirm = vi.fn();
    fixture.componentInstance.confirm.subscribe(confirm);
    expect(confirm).not.toHaveBeenCalled();
    buttons[2].click();
    expect(confirm).toHaveBeenCalledOnce();
  });

  it('prevents confirmation when invalid or offline and prevents concurrent actions while saving', () => {
    const { fixture, buttons, draft, element } = render();
    fixture.componentRef.setInput('offline', true);
    fixture.detectChanges();
    expect(buttons[2].disabled).toBe(true);
    expect(element.querySelector('[role=status]')?.textContent).toContain('examReview.offline');
    fixture.componentRef.setInput('offline', false);
    const rows = [{ ...draft.input.rows[0], email: 'invalid' }, draft.input.rows[1]];
    fixture.componentRef.setInput('draft', {
      ...draft, input: { ...draft.input, rows }, duplicates: duplicateMailboxes(rows),
      canConfirm: false, invalidRows: [true, false],
    });
    fixture.detectChanges();
    expect(buttons[2].disabled).toBe(true);
    expect(element.querySelector('[role=alert]')?.textContent).toContain('examReview.rowError');
    const participants = element.querySelectorAll('ol li');
    expect(participants[0].textContent).toContain('examReview.invalid');
    expect(participants[1].textContent).toContain('examReview.ready');
    fixture.componentRef.setInput('draft', draft);
    fixture.componentRef.setInput('loading', true);
    fixture.detectChanges();
    for (const button of buttons) expect(button.disabled).toBe(true);
    expect(buttons[2].querySelector('[aria-live="polite"]')?.textContent).toContain('ref_tests.create.form.submitting');
  });

  it('allows cancellation or retry but prevents editing an uncertain submission', async () => {
    const { fixture, buttons, element } = render();
    fixture.componentRef.setInput('error', 'examReview.uncertain');
    await fixture.whenStable();

    expect(element.querySelector('[role=alert]')?.textContent).toContain('examReview.uncertain');
    expect(buttons[0].disabled).toBe(true);
    expect(buttons[1].disabled).toBe(false);
    expect(buttons[2].textContent).toContain('common.retry');
    const retry = vi.fn();
    fixture.componentInstance.confirm.subscribe(retry);
    buttons[2].click();
    expect(retry).toHaveBeenCalledOnce();
  });

  it('validates names and mailbox format before confirmation', () => {
    const row = { firstName: 'First', lastName: 'Row', email: 'row@example.test' };
    expect(validParticipant(row)).toBe(true);
    expect(validParticipant({ ...row, firstName: ' ' })).toBe(false);
    expect(validParticipant({ ...row, lastName: 'x'.repeat(257) })).toBe(false);
    expect(validParticipant({ ...row, email: 'invalid' })).toBe(false);
    expect(validParticipant({ ...row, email: 'wrong@@example.test' })).toBe(false);
  });
});
