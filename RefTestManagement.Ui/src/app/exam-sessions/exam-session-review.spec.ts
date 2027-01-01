import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import { newPublicationDraft, publicationInput } from '../ref-tests/create/publication-draft';
import { newScoringDraft, scoringInput } from '../ref-tests/create/scoring-draft';
import { freshScheduleDraft, resolveSchedule, scheduleDraft, ScheduleDraft } from '../shared/components/exam-schedule/schedule-time';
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
    const schedule: ScheduleDraft = {
      ...scheduleDraft(undefined, 604_823), mode: 'AT_OPENING', immediate: false,
      opensAt: '2030-03-29T11:25',
    };
    const scoring = newScoringDraft({
      correct: 1, inCorrect: -1, notAnswered: 0, passingPercentage: 75,
      negativeScore: false, penalizeGuessingStrategy: true,
    });
    const publication = newPublicationDraft({
      score: 'IMMEDIATE', review: 'SESSION_CLOSE', revision: 1,
      scoreModes: ['IMMEDIATE', 'MANUAL', 'SESSION_CLOSE'], reviewModes: ['MANUAL', 'SESSION_CLOSE'],
    }, true)!;
    const draft: SessionReview = {
      schedule,
      scoring,
      publication,
      input: {
        ...scoringInput(scoring),
        ...publicationInput(publication),
        name: 'Evening', requestId: 'request', title: { id: 'existing' }, rows,
        selection: 'FIXED', specificQuestionNumbers: ['2.1', '1.4'], numberOfQuestions: 2,
        maxTimeInMinutes: 45, sendAutomatedInvitations: true, sendAutomatedResults: false,
        schedule: resolveSchedule(schedule),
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

  it('shows Brussels time and both DST offsets, flags shared mailboxes and preserves row order', () => {
    const { fixture, element, buttons, draft } = render();
    expect(element.querySelector('#review-heading')?.getAttribute('aria-describedby')).toBe('review-session-name');
    expect(element.querySelector('#review-session-name')?.textContent).toContain(draft.input.name);
    expect(element.querySelector('#review-roster')?.textContent).toContain('Participants (2)');
    expect(Array.from(buttons, (button) => button.textContent?.trim())).toEqual([
      'examReview.back', 'common.cancel', 'examReview.confirm',
    ]);
    const rules = element.querySelector('app-scoring-settings')!;
    expect(rules.querySelector('input,button,select')).toBeNull();
    expect(rules.textContent).toContain('75');
    const publication = element.querySelector('app-publication-settings')!;
    expect(publication.querySelector('input,button,select')).toBeNull();
    expect(publication.textContent).toContain('publicationCreation.IMMEDIATE');
    expect(publication.textContent).toContain('publicationCreation.SESSION_CLOSE');
    const rows = element.querySelectorAll('ol li');
    expect(rows.length).toBe(2);
    expect(rows[0].textContent).toContain('First Row');
    expect(rows[1].textContent).toContain('Second Row');
    for (const row of rows) expect(row.textContent).toContain('examReview.duplicate');
    const summary = element.querySelector('app-exam-schedule')!;
    expect(summary.querySelector('input')).toBeNull();
    const [invitation, opening, deadline] = summary.querySelectorAll('dd');
    expect(invitation.textContent).toContain('examSchedule.AT_OPENING');
    expect(invitation.querySelector('time')?.dateTime).toBe('2030-03-29T10:25:00.000Z');
    expect(opening.querySelector('time')?.dateTime).toBe('2030-03-29T10:25:00.000Z');
    expect(opening.textContent).toContain('11:25');
    expect(opening.textContent).toContain('Europe/Brussels (UTC+01:00)');
    expect(draft.input.schedule?.validity).toBe('PT604823S');
    expect(deadline.querySelector('time')?.dateTime).toBe('2030-04-05T10:25:23.000Z');
    expect(deadline.textContent).toContain('12:25:23');
    expect(deadline.textContent).toContain('Europe/Brussels (UTC+02:00)');
    expect(summary.textContent).toContain('examSchedule.validity');
    const seconds = Array.from(summary.querySelectorAll('dt')).find(term => term.textContent?.trim() === 'examSchedule.seconds');
    expect(seconds?.nextElementSibling?.textContent?.trim()).toBe('23');
    for (const text of ['Training', '45', '2.1, 1.4', 'examReview.direct', 'examReview.lock']) {
      expect(element.textContent).toContain(text);
    }
    const confirm = vi.fn();
    fixture.componentInstance.confirm.subscribe(confirm);
    expect(confirm).not.toHaveBeenCalled();
    buttons[2].click();
    expect(confirm).toHaveBeenCalledOnce();
  });

  it('shows the edited fixed list and timed invitation exactly as reviewed for submission', () => {
    const { fixture, element, draft } = render();
    const schedule = {
      ...freshScheduleDraft('SCHEDULED', 3_600),
      opensAt: '2030-02-11T10:15', invitationAt: '2030-02-10T09:00',
    };
    const input = {
      ...draft.input, numberOfQuestions: 3, maxTimeInMinutes: 27,
      specificQuestionNumbers: ['09-a', '01.b', '2.1'], schedule: resolveSchedule(schedule),
    };
    fixture.componentRef.setInput('draft', { ...draft, schedule, input });
    fixture.detectChanges();
    const settings = element.querySelector('dl')!;
    const value = (label: string) => Array.from(settings.querySelectorAll('dt'))
      .find(term => term.textContent?.trim() === label)?.nextElementSibling?.textContent?.trim();
    expect(value('ref_tests.create.form.number_of_questions.label')).toBe('3 · examReview.FIXED');
    expect(value('ref_tests.create.form.max_time_in_minutes.label')).toBe('27');
    expect(value('examReview.fixedNumbers')).toBe('09-a, 01.b, 2.1');
    expect(value('examSchedule.automatic')).toBe('examSchedule.SCHEDULED');
    const times = element.querySelectorAll<HTMLTimeElement>('app-exam-schedule time');
    expect(times[0]?.dateTime).toBe(input.schedule?.invitationAt);
    expect(times[1]?.dateTime).toBe('2030-02-11T09:15:00.000Z');
    expect(settings.textContent).not.toContain('1.4');
  });

  it('prevents confirmation when invalid or offline and prevents concurrent actions while saving', () => {
    const { fixture, buttons, draft, element } = render();
    fixture.componentRef.setInput('error', 'examSchedule.invalid');
    fixture.detectChanges();
    expect(element.querySelector('[role=alert]')?.textContent).toContain('examSchedule.invalid');
    expect(buttons[2].disabled).toBe(true);
    expect(buttons[0].disabled).toBe(false);
    fixture.componentRef.setInput('error', '');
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
    fixture.componentRef.setInput('blocked', true);
    await fixture.whenStable();
    expect(buttons[2].disabled).toBe(true);
    expect(buttons[0].disabled).toBe(false);
    expect(element.querySelector('[role=alert]')?.textContent).toContain('featureCreation.incompatible');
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
    fixture.componentRef.setInput('replayDenied', 'scoring.replayDenied');
    fixture.detectChanges();
    expect(element.querySelector('[role=alert]')?.textContent).toContain('scoring.replayDenied');
    expect(buttons[2].disabled).toBe(true);
    expect(buttons[0].disabled).toBe(true);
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
