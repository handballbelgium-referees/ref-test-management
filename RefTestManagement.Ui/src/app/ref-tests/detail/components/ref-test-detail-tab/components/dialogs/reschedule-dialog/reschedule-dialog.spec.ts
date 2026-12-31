import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { of } from 'rxjs';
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

  beforeEach(() => {
    vi.resetAllMocks();
    individual.mockReturnValue(response());
    TestBed.configureTestingModule({
      imports: [RescheduleDialog],
      providers: [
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
    const deadline = fixture.nativeElement.querySelector('[name="startBefore"]') as HTMLInputElement;
    deadline.value = '2099-01-06T11:00';
    deadline.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  });

  function click(index = -1): void {
    const buttons = Array.from<HTMLButtonElement>(fixture.nativeElement.querySelectorAll('button'));
    buttons.at(index)!.click();
    fixture.detectChanges();
  }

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
