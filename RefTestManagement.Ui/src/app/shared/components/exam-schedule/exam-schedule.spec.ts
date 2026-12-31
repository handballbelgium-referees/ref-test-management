import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ExamSchedule } from './exam-schedule';
import { resolveSchedule, scheduleDraft, ScheduleDraft } from './schedule-time';

describe('ExamSchedule', () => {
  beforeEach(() => {
    vi.spyOn(Date, 'now').mockReturnValue(Date.parse('2027-02-01T08:00:00Z'));
    TestBed.configureTestingModule({
      imports: [ExamSchedule],
      providers: [provideTranslateService({ fallbackLang: 'en' })],
    });
    TestBed.inject(TranslateService).use('en');
  });
  afterEach(() => { vi.restoreAllMocks(); });

  function render(patch: Partial<ScheduleDraft> = {}) {
    const fixture = TestBed.createComponent(ExamSchedule);
    fixture.componentRef.setInput('draft', {
      ...scheduleDraft(), timeZoneId: 'Europe/Brussels', ...patch,
    });
    fixture.componentRef.setInput('durationMinutes', 30);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    const field = (name: string) => element.querySelector<HTMLInputElement | HTMLSelectElement>('[name=' + name + ']')!;
    const set = (name: string, value: string) => {
      const control = field(name);
      control.value = value;
      control.dispatchEvent(new Event(control.tagName === 'SELECT' ? 'change' : 'input'));
      fixture.detectChanges();
    };
    return { fixture, element, field, set, draft: fixture.componentInstance.draft };
  }

  it('keeps opening and an exclusive start deadline visible with automatic email off', () => {
    const { field, element, set, draft } = render();
    expect(field('invitationMode').value).toBe('DISABLED');
    expect(element.textContent).toContain('examSchedule.estimate');
    set('opening', 'date');
    set('opensAt', '2027-02-11T09:00');
    set('deadline', 'fixed');
    set('startBefore', '2027-02-18T09:00');
    expect(resolveSchedule(draft())).toEqual({
      mode: 'DISABLED', timeZoneId: 'Europe/Brussels', opensAt: '2027-02-11T09:00:00+01:00',
      startBefore: '2027-02-18T09:00:00+01:00',
    });
    expect(element.querySelector('dl')?.textContent).toContain('examSchedule.startBefore');
    expect(element.textContent).toContain('examSchedule.finish');
    expect(element.textContent).not.toContain('examSchedule.estimate');
  });

  it('keeps the entered times through validation errors and asks which repeated hour to use', () => {
    const { element, field, draft, set } = render({ immediate: false });
    set('opensAt', '2027-03-28T02:30');
    expect(element.querySelector('[aria-live]')?.textContent).toContain('examSchedule.errors.gap');
    expect(field('opensAt').value).toBe('2027-03-28T02:30');
    set('opensAt', '2027-10-31T02:30');
    expect(element.textContent).toContain('examSchedule.errors.fold');
    expect(field('opensAtOffset').value).toBe('');
    expect(field('opensAtOffset').closest('label')?.textContent).toContain('UTC+02:00');
    set('opensAtOffset', '+01:00');
    expect(resolveSchedule(draft())?.opensAt).toBe('2027-10-31T02:30:00+01:00');
    expect(element.textContent).toContain('Europe/Brussels (UTC+01:00)');
    set('timeZoneId', 'UTC');
    expect(field('opensAt').value).toBe('2027-10-31T02:30');
    expect(draft().opensAtOffset).toBe('');
    set('timeZoneId', 'Europe/Brussels');
    expect(resolveSchedule(draft())).toBeNull();
    set('opensAtOffset', '+02:00');
    expect(resolveSchedule(draft())?.opensAt).toBe('2027-10-31T02:30:00+02:00');
  });

  it('updates the parent, preserves hidden values, and rejects late invitations and zero validity', () => {
    const { element, field, set, draft } = render({ immediate: false, opensAt: '2027-02-11T09:00' });
    const onDraft = vi.fn();
    draft.subscribe(onDraft);
    set('invitationMode', 'SCHEDULED');
    set('invitationAt', '2027-02-11T10:00');
    expect(element.textContent).toContain('examSchedule.errors.late');
    set('invitationMode', 'AS_SOON_AS_ELIGIBLE');
    expect(resolveSchedule(draft())).not.toHaveProperty('invitationAt');
    set('invitationMode', 'SCHEDULED');
    expect(field('invitationAt').value).toBe('2027-02-11T10:00');
    set('invitationAt', '2027-02-01T09:00');
    set('days', '0');
    expect(element.textContent).toContain('examSchedule.errors.interval');
    set('hours', '2');
    expect(resolveSchedule(draft())?.validity).toBe('PT7200S');
    expect(onDraft).toHaveBeenLastCalledWith(draft());
  });

  it('supports a retained opening on edit, freezes controls during saving and shows a read-only review', () => {
    const { fixture, element } = render({ immediate: false, opensAt: '2027-01-31T09:00' });
    expect(element.textContent).toContain('examSchedule.errors.past');
    fixture.componentRef.setInput('currentOpening', '2027-01-31T08:00:00Z');
    fixture.componentRef.setInput('disabled', true);
    fixture.detectChanges();
    expect(element.querySelector('fieldset')?.disabled).toBe(true);
    expect(element.textContent).not.toContain('examSchedule.errors.past');
    fixture.componentRef.setInput('readOnly', true);
    fixture.detectChanges();
    expect(element.querySelector('input, select')).toBeNull();
    expect(element.querySelector('dl')?.textContent).toContain('09:00:00');
    expect(element.textContent).toContain('examSchedule.duration');
  });
});
