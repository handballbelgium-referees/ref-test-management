import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ExamSchedule } from './exam-schedule';
import { freshScheduleDraft, resolveSchedule, scheduleDraft, ScheduleDraft, seedValidity } from './schedule-time';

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
      ...scheduleDraft(), ...patch,
    });
    fixture.componentRef.setInput('durationMinutes', 30);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    const field = (name: string) => element.querySelector<HTMLInputElement | HTMLSelectElement>('[name=' + name + ']')!;
    const setDateTime = (name: string, date: string, time: string) => {
      const picker = element.querySelector<HTMLElement>('app-datetime-picker[data-field=' + name + ']')!;
      for (const [selector, value] of [['app-datepicker', date], ['app-time-picker', time]]) {
        const input = picker.querySelector<HTMLInputElement>(selector + ' input')!;
        input.value = value;
        input.dispatchEvent(new Event('input'));
        input.dispatchEvent(new Event('blur'));
        fixture.detectChanges();
      }
    };
    const set = (name: string, value: string) => {
      const control = field(name);
      control.value = value;
      control.dispatchEvent(new Event(control.tagName === 'SELECT' ? 'change' : 'input'));
      fixture.detectChanges();
    };
    return { fixture, element, field, set, setDateTime, draft: fixture.componentInstance.draft };
  }

  it.each(['AT_OPENING', 'SCHEDULED'] as const)('requires new times when copying %s', mode => {
    const { field, element, set, setDateTime, draft } = render(freshScheduleDraft(mode, 3_600));
    expect(field('opening').disabled).toBe(true);
    expect(field('opening').value).toBe('date');
    const help = element.querySelector('#required-opening')!;
    expect(help.textContent).toContain(mode === 'SCHEDULED' ? 'examSchedule.newTimes' : 'examSchedule.newOpening');
    const group = element.querySelector('[data-field=opensAt]')!.closest('[role=group]')!;
    expect(group.getAttribute('aria-describedby')).toBe('required-opening opensAt-error');
    expect(resolveSchedule(draft())).toBeNull();
    setDateTime('opensAt', '31/01/2027', '09:00');
    expect(element.textContent).toContain('examSchedule.errors.future');
    expect(element.textContent).not.toContain('examSchedule.errors.past');
    setDateTime('opensAt', '11/02/2027', '09:00');
    expect(group.getAttribute('aria-describedby')).toBe('required-opening');
    if (mode === 'SCHEDULED') {
      expect(resolveSchedule(draft())).toBeNull();
      setDateTime('invitationAt', '10/02/2027', '11:00');
      expect(resolveSchedule(draft())?.invitationAt).toBe('2027-02-10T11:00:00+01:00');
    }
    expect(resolveSchedule(draft())).toMatchObject({ mode, opensAt: '2027-02-11T09:00:00+01:00' });
    set('invitationMode', 'AS_SOON_AS_ELIGIBLE');
    expect(field('opening').disabled).toBe(false);
    expect(element.querySelector('#required-opening')).toBeNull();
    set('opening', 'now');
    expect(resolveSchedule(draft())).not.toHaveProperty('opensAt');
    set('invitationMode', mode);
    expect(draft().immediate).toBe(false);
    expect(field('opening').disabled).toBe(true);
    expect(resolveSchedule(draft())?.opensAt).toBe('2027-02-11T09:00:00+01:00');
  });

  it('allows immediate opening in ordinary drafts and requires an explicit one after switching a copied draft', () => {
    const ordinary = render();
    ordinary.set('invitationMode', 'AT_OPENING');
    expect(ordinary.field('opening').disabled).toBe(false);
    expect(resolveSchedule(ordinary.draft())?.mode).toBe('AT_OPENING');
    expect(ordinary.element.querySelector('[data-field=opensAt]')).toBeNull();

    const copied = render(freshScheduleDraft('DISABLED', 900));
    copied.set('invitationMode', 'SCHEDULED');
    expect(copied.field('opening').disabled).toBe(true);
    expect(copied.draft().immediate).toBe(false);
    expect(resolveSchedule(copied.draft())).toBeNull();
    expect(copied.element.querySelector('[data-field=opensAt]')).not.toBeNull();
  });

  it('allows immediate email with inherited windows but hides new invitation enrollment when disabled', () => {
    const { fixture, element, field, set, draft } = render();
    fixture.componentRef.setInput('customWindows', false);
    fixture.detectChanges();
    expect(element.querySelector('[name=opening], [name=deadline]')).toBeNull();
    const modes = field('invitationMode') as HTMLSelectElement;
    expect(Array.from(modes.options, choice => choice.value)).toEqual(['DISABLED', 'AS_SOON_AS_ELIGIBLE']);
    set('invitationMode', 'AS_SOON_AS_ELIGIBLE');
    fixture.componentRef.setInput('automaticInvitations', false);
    fixture.detectChanges();
    expect(element.querySelector('[name=invitationMode]')).toBeNull();
    expect(draft().mode).toBe('AS_SOON_AS_ELIGIBLE');
  });

  it('keeps opening and an exclusive start deadline visible with automatic email off', () => {
    const { field, element, set, setDateTime, draft } = render();
    expect(element.querySelector('[name=timeZoneId]')).toBeNull();
    expect(field('invitationMode').value).toBe('DISABLED');
    expect(element.textContent).toContain('examSchedule.estimate');
    set('opening', 'date');
    setDateTime('opensAt', '11/02/2027', '09:00');
    set('deadline', 'fixed');
    setDateTime('startBefore', '18/02/2027', '09:00');
    expect(resolveSchedule(draft())).toEqual({
      mode: 'DISABLED', timeZoneId: 'Europe/Brussels', opensAt: '2027-02-11T09:00:00+01:00',
      startBefore: '2027-02-18T09:00:00+01:00',
    });
    const seconds = element.querySelector<HTMLSelectElement>('[data-field=startBefore] select')!;
    seconds.value = '47';
    seconds.dispatchEvent(new Event('change'));
    expect(resolveSchedule(draft())?.startBefore).toBe('2027-02-18T09:00:47+01:00');
    expect(element.querySelector('dl')?.textContent).toContain('examSchedule.startBefore');
    expect(element.textContent).toContain('examSchedule.finish');
    expect(element.textContent).not.toContain('examSchedule.estimate');
  });

  it('keeps the entered times through validation errors and asks which repeated hour to use', () => {
    const { element, field, draft, set, setDateTime } = render({ immediate: false });
    setDateTime('opensAt', '28/03/2027', '02:30');
    const group = element.querySelector('[data-field=opensAt]')!.closest('[role=group]')!;
    expect(group.getAttribute('aria-invalid')).toBe('true');
    const error = group.querySelector('[aria-live]')!;
    expect(group.getAttribute('aria-describedby')).toBe(error.id);
    expect(error.textContent).toContain('examSchedule.errors.gap');
    expect(draft().opensAt).toBe('2027-03-28T02:30:00');
    setDateTime('opensAt', '31/10/2027', '02:30');
    expect(element.textContent).toContain('examSchedule.errors.fold');
    expect(field('opensAtOffset').value).toBe('');
    expect(field('opensAtOffset').closest('label')?.textContent).toContain('UTC+02:00');
    set('opensAtOffset', '+01:00');
    expect(resolveSchedule(draft())?.opensAt).toBe('2027-10-31T02:30:00+01:00');
    expect(element.textContent).toContain('Europe/Brussels (UTC+01:00)');
    setDateTime('opensAt', '31/10/2027', '02:30');
    expect(draft().opensAtOffset).toBe('+01:00');
    setDateTime('opensAt', '31/10/2027', '02:31');
    expect(draft().opensAtOffset).toBe('');
    expect(resolveSchedule(draft())).toBeNull();
    set('opensAtOffset', '+02:00');
    expect(resolveSchedule(draft())?.opensAt).toBe('2027-10-31T02:31:00+02:00');
  });

  it('updates the parent, preserves hidden values, and rejects late invitations and zero validity', () => {
    const { element, set, setDateTime, draft } = render({ immediate: false, opensAt: '2027-02-11T09:00' });
    const onDraft = vi.fn();
    draft.subscribe(onDraft);
    set('invitationMode', 'SCHEDULED');
    setDateTime('invitationAt', '11/02/2027', '10:00');
    expect(element.textContent).toContain('examSchedule.errors.late');
    set('invitationMode', 'AS_SOON_AS_ELIGIBLE');
    expect(resolveSchedule(draft())).not.toHaveProperty('invitationAt');
    set('invitationMode', 'SCHEDULED');
    expect(element.querySelector<HTMLInputElement>('[data-field=invitationAt] app-time-picker input')?.value).toBe('10:00');
    setDateTime('invitationAt', '01/02/2027', '09:00');
    set('days', '0');
    expect(element.textContent).toContain('examSchedule.errors.interval');
    set('hours', '2');
    expect(resolveSchedule(draft())?.validity).toBe('PT7200S');
    expect(onDraft).toHaveBeenLastCalledWith(draft());
  });

  it('keeps an edited window across refreshes even after re-entering the default seconds', () => {
    const { field, set, draft } = render(scheduleDraft(undefined, 3_615));
    expect(field('seconds').value).toBe('15');
    set('invitationMode', 'AT_OPENING');
    expect(resolveSchedule(seedValidity(draft(), 31))?.validity).toBe('PT31S');
    set('seconds', '42');
    expect(resolveSchedule(draft())?.validity).toBe('PT3642S');
    set('seconds', '15');
    expect(seedValidity(draft(), 31)).toBe(draft());
    expect(resolveSchedule(draft())?.validity).toBe('PT3615S');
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
