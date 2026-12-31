import { signal } from '@angular/core';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { NEVER, of } from 'rxjs';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import {
  RescheduleExamSessionGQL, RescheduleRefTestGQL, ScheduleChangeFragment, StaffScheduleFragment,
} from '../../../../../../../../../graphql/generated';
import { PermissionsService } from '../../../../../../../auth/services/permissions';
import { Banner } from '../../../../../../../services/banner';
import { RescheduleDialog } from './reschedule-dialog';

const schedule: StaffScheduleFragment = {
  opensAtUtc: '2099-01-01T10:00:00Z', startBeforeUtc: '2099-01-05T10:00:00Z',
  mode: 'DISABLED', invitationAtUtc: null, timeZoneId: 'Europe/Brussels', validitySeconds: null,
};
const change: ScheduleChangeFragment = {
  previous: schedule, proposed: { ...schedule, startBeforeUtc: '2099-01-06T10:00:00Z' },
  errorCode: null, previewFingerprint: 'review', applied: false, refreshFailed: false,
  reopeningRequired: false, answerKeyExposed: false,
  affectedCount: 1, deliveredCount: 1, excludedCount: 0, isOverride: true,
};

describe('RescheduleDialog', () => {
  let fixture: ComponentFixture<RescheduleDialog>;
  const individual = vi.fn();
  const session = vi.fn();
  const saved = vi.fn();
  const refresh = vi.fn();
  const cancel = vi.fn();
  const permissions = { refresh: vi.fn() };
  const banner = { success: vi.fn(), warning: vi.fn(), error: vi.fn() };
  const response = (result: Partial<ScheduleChangeFragment> = {}) => of(
    { loading: true },
    { data: { rescheduleRefTest: { scheduleChangePayload: { ...change, ...result } } } },
  );

  const disabled = signal<string[]>([]);
  const features = { has: (action: string) => !disabled().includes(action) };
  beforeEach(() => {
    disabled.set([]);
    vi.resetAllMocks();
    individual.mockReturnValue(response());
    TestBed.configureTestingModule({
      imports: [RescheduleDialog],
      providers: [
        { provide: FeatureCapabilities, useValue: features },
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: RescheduleRefTestGQL, useValue: { mutate: individual } },
        { provide: RescheduleExamSessionGQL, useValue: { mutate: session } },
        { provide: PermissionsService, useValue: permissions },
        { provide: Banner, useValue: banner },
      ],
    });
    fixture = TestBed.createComponent(RescheduleDialog);
    const ref = fixture.componentRef;
    ref.setInput('show', true);
    ref.setInput('targetId', 'exam');
    ref.setInput('schedule', schedule);
    ref.setInput('version', 9);
    ref.setInput('durationMinutes', 30);
    fixture.componentInstance.cancel.subscribe(cancel);
    fixture.componentInstance.saved.subscribe(saved);
    fixture.componentInstance.refresh.subscribe(refresh);
    fixture.detectChanges();
    const deadline = fixture.nativeElement.querySelector(
      'app-datetime-picker[data-field=startBefore] app-datepicker input',
    ) as HTMLInputElement;
    deadline.value = '06/01/2099';
    deadline.dispatchEvent(new Event('input'));
    deadline.dispatchEvent(new Event('blur'));
    fixture.detectChanges();
  });

  it('drops the reviewed move when individual corrections are disabled', () => {
    click();
    expect(individual).toHaveBeenCalledOnce();
    disabled.set(['MoveAttemptWindow']);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('featureAccess.unavailable');
    fixture.componentInstance['submit']();
    expect(individual).toHaveBeenCalledOnce();
    expect(session).not.toHaveBeenCalled();
  });

  function click(index = -1): void {
    const buttons = Array.from<HTMLButtonElement>(fixture.nativeElement.querySelectorAll('button'));
    buttons.at(index)!.click();
    fixture.detectChanges();
  }

  it('dismisses the calendar before the dialog and restores the previous scroll lock', () => {
    const ref = fixture.componentRef;
    const root: HTMLElement = fixture.nativeElement;
    ref.setInput('show', false);
    fixture.detectChanges();
    const previous = document.body.style.overflow;
    try {
      document.body.style.overflow = 'auto';
      ref.setInput('show', true);
      fixture.detectChanges();
      expect(document.body.style.overflow).toBe('hidden');
      const date = root.querySelector<HTMLInputElement>('app-datepicker input')!;
      date.focus();
      fixture.detectChanges();
      expect(root.querySelector('app-datepicker-calendar')).toBeTruthy();
      const escape = () => date.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      escape();
      fixture.detectChanges();
      expect(root.querySelector('app-datepicker-calendar')).toBeNull();
      expect(cancel).not.toHaveBeenCalled();
      escape();
      expect(cancel).toHaveBeenCalledOnce();
      ref.setInput('show', false);
      fixture.detectChanges();
      expect(document.body.style.overflow).toBe('auto');
    } finally {
      document.body.style.overflow = previous;
    }
  });

  it('keeps the dialog open and the actions disabled while review is pending', () => {
    individual.mockReturnValueOnce(NEVER);
    click();
    const root: HTMLElement = fixture.nativeElement;
    const dialog = root.querySelector('[role=dialog]')!;
    expect(dialog.getAttribute('aria-busy')).toBe('true');
    expect(dialog.textContent).toContain('common.processing');
    expect(dialog.querySelector('button:enabled')).toBeNull();
    dialog.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(cancel).not.toHaveBeenCalled();
  });

  it('cancels without sending a command', () => {
    click(0);
    expect(cancel).toHaveBeenCalledOnce();
    expect(individual).not.toHaveBeenCalled();
    expect(session).not.toHaveBeenCalled();
  });

  it('focuses the delivered warning and binds confirmation to the exact reviewed input', async () => {
    await fixture.whenStable();
    click();
    await fixture.whenStable();
    const review = individual.mock.calls[0][0].variables.input;
    expect(review).toEqual({ id: 'exam', expectedVersion: 9, schedule: expect.objectContaining({
      startBefore: '2099-01-06T11:00:00+01:00',
    }) });
    const warning = fixture.nativeElement.querySelector('#delivered-warning');
    expect(warning.textContent).toContain('scheduleEdit.warning');
    expect(document.activeElement?.contains(warning)).toBe(true);
    expect(fixture.nativeElement.querySelector('[aria-describedby="delivered-warning"]')).toBeTruthy();
    expect(fixture.nativeElement.textContent).toContain('Europe/Brussels (UTC+01:00)');
    expect(fixture.nativeElement.querySelectorAll('app-schedule-summary')).toHaveLength(2);
    expect(saved).not.toHaveBeenCalled();

    refetchSameSchedule();
    individual.mockReturnValueOnce(response({ applied: true, refreshFailed: true }));
    click();
    expect(individual.mock.calls[1][0].variables.input).toEqual({ ...review, previewFingerprint: 'review' });
    expect(saved).toHaveBeenCalledOnce();
    expect(banner.warning).toHaveBeenCalledWith('scheduleEdit.refreshFailed');
    expect(session).not.toHaveBeenCalled();
  });

  function refetchSameSchedule(): void {
    fixture.componentRef.setInput('schedule', { ...schedule });
    fixture.detectChanges();
  }

  it('wraps reverse tab from the preview warning and editor heading to the final action', () => {
    const root: HTMLElement = fixture.nativeElement;
    const reverse = () => {
      const key = new KeyboardEvent('keydown', { key: 'Tab', shiftKey: true, bubbles: true, cancelable: true });
      document.activeElement?.dispatchEvent(key);
      expect(key.defaultPrevented).toBe(true);
      expect(document.activeElement).toBe(Array.from(root.querySelectorAll('button')).at(-1));
    };
    click();
    expect(document.activeElement).toBe(root.querySelector('[role=status]'));
    reverse();
    click(-2);
    expect(document.activeElement).toBe(root.querySelector('h2'));
    reverse();
  });

  it('uses the session operation and allows Escape after review with no write', () => {
    session.mockReturnValue(of({ data: { rescheduleExamSession: { scheduleChangePayload: change } } }));
    fixture.componentRef.setInput('session', true);
    fixture.detectChanges();
    click();
    fixture.nativeElement.querySelector('[role="dialog"]').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(cancel).toHaveBeenCalledOnce();
    expect(session).toHaveBeenCalledOnce();
    expect(session.mock.calls[0][0].variables.input.previewFingerprint).toBeUndefined();
    expect(individual).not.toHaveBeenCalled();
  });

  it('discards the review after a version change and retains the edited deadline', () => {
    click();
    fixture.componentRef.setInput('version', 10);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('scheduleEdit.stale');
    click();
    const input = individual.mock.calls[1][0].variables.input;
    expect(input.previewFingerprint).toBeUndefined();
    expect(input.expectedVersion).toBe(10);
    expect(input.schedule.startBefore).toBe('2099-01-06T11:00:00+01:00');
  });

  it('requires another review if the roster changed between review and save', () => {
    click();
    individual.mockReturnValueOnce(response({ errorCode: 'REFTEST_SCHEDULE_CONFLICT' }));
    click();
    expect(refresh).toHaveBeenCalledOnce();
    expect(saved).not.toHaveBeenCalled();
    click();
    expect(individual.mock.calls[2][0].variables.input.previewFingerprint).toBeUndefined();
  });

  it('requires a new acknowledgement after editing a reopening proposal', () => {
    individual.mockReturnValue(response({ reopeningRequired: true, answerKeyExposed: true }));
    click();
    const root: HTMLElement = fixture.nativeElement;
    expect(root.textContent).toContain('publicationWarnings.exposed');
    expect(root.textContent).toContain('publicationWarnings.reopen');
    click();
    expect(individual).toHaveBeenCalledOnce();
    root.querySelector<HTMLInputElement>('input[type=checkbox]')!.click();
    fixture.detectChanges();
    click(-2);
    click();
    expect(root.querySelector<HTMLInputElement>('input[type=checkbox]')!.checked).toBe(false);
    expect(individual.mock.calls[1][0].variables.input.acknowledgeReopening).toBeUndefined();
    root.querySelector<HTMLInputElement>('input[type=checkbox]')!.click();
    fixture.detectChanges();
    individual.mockReturnValueOnce(response({ applied: true }));
    click();
    expect(individual.mock.calls[2][0].variables.input).toEqual({
      ...individual.mock.calls[1][0].variables.input, previewFingerprint: 'review', acknowledgeReopening: true,
    });
    expect(saved).toHaveBeenCalledOnce();
  });

  it('clears session acknowledgement on a stale review', () => {
    const preview = { ...change, reopeningRequired: true };
    const result = (payload: ScheduleChangeFragment) =>
      of({ data: { rescheduleExamSession: { scheduleChangePayload: payload } } });
    session.mockReturnValue(result(preview));
    fixture.componentRef.setInput('session', true);
    fixture.detectChanges();
    click();
    expect(fixture.nativeElement.textContent).not.toContain('publicationWarnings.exposed');
    fixture.nativeElement.querySelector('input[type=checkbox]').click();
    fixture.detectChanges();
    session.mockReturnValueOnce(result({ ...preview, errorCode: 'REFTEST_SCHEDULE_STALE' }));
    click();
    expect(session.mock.calls[1][0].variables.input.acknowledgeReopening).toBe(true);
    expect(refresh).toHaveBeenCalledOnce();
    expect(saved).not.toHaveBeenCalled();
    click();
    expect(session.mock.calls[2][0].variables.input.previewFingerprint).toBeUndefined();
    expect(fixture.nativeElement.querySelector('input[type=checkbox]').checked).toBe(false);
  });

  it('clears the preview and rechecks permission on revocation', () => {
    click();
    individual.mockReturnValueOnce(response({ errorCode: 'REFTEST_SCHEDULE_FORBIDDEN' }));
    click();
    expect(permissions.refresh).toHaveBeenCalledOnce();
    expect(cancel).toHaveBeenCalledOnce();
    expect(refresh).toHaveBeenCalledOnce();
    expect(saved).not.toHaveBeenCalled();
    expect(fixture.nativeElement.querySelector('#delivered-warning')).toBeNull();
  });
});
