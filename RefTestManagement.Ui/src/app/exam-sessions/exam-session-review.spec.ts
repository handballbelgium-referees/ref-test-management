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
    TestBed.inject(TranslateService).use('en');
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
    const { fixture, element, buttons } = render();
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
    fixture.componentRef.setInput('draft', { ...draft, canConfirm: false, invalidRows: [true, false] });
    fixture.detectChanges();
    expect(buttons[2].disabled).toBe(true);
    expect(element.querySelector('[role=alert]')?.textContent).toContain('examReview.rowError');
    fixture.componentRef.setInput('draft', draft);
    fixture.componentRef.setInput('loading', true);
    fixture.detectChanges();
    for (const button of buttons) expect(button.disabled).toBe(true);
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
