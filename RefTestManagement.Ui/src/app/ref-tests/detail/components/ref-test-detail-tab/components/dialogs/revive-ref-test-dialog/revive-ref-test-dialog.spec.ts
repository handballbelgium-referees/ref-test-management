import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { ReviveRefTestDialog } from './revive-ref-test-dialog';

const closedWindow = {
  canReplace: true, version: 4, durationMinutes: 30,
  schedule: {
    mode: 'AT_OPENING', timeZoneId: 'UTC', opensAtUtc: '2000-01-01T10:00:00Z',
    startBeforeUtc: '2000-01-02T10:00:00Z', invitationAtUtc: '2000-01-01T10:00:00Z', validitySeconds: null,
  },
};

describe('ReviveRefTestDialog', () => {
  let fixture: ComponentFixture<ReviveRefTestDialog>;
  const confirmed = vi.fn();
  const cancelled = vi.fn();

  beforeEach(() => {
    vi.clearAllMocks();
    TestBed.configureTestingModule({
      imports: [ReviveRefTestDialog],
      providers: [provideTranslateService({ fallbackLang: 'en' })],
    });
    fixture = TestBed.createComponent(ReviveRefTestDialog);
    fixture.componentRef.setInput('show', true);
    fixture.componentRef.setInput('loading', false);
    fixture.componentRef.setInput('bannerManager', new IsolatedBannerManager());
    fixture.componentInstance['confirm'].subscribe(confirmed);
    fixture.componentInstance['cancel'].subscribe(cancelled);
    fixture.detectChanges();
  });

  function footer(): HTMLButtonElement[] {
    return Array.from(fixture.nativeElement.querySelectorAll('[role="dialog"] > div:last-child button'));
  }

  it('does not send a version or schedule for the original revive command', () => {
    expect(fixture.nativeElement.querySelector('app-exam-schedule')).toBeNull();
    footer()[1].click();
    expect(confirmed).toHaveBeenCalledWith(undefined);
  });

  it('allows cancellation but no revive if the reschedule grant is missing', () => {
    fixture.componentRef.setInput('closedWindow', { ...closedWindow, canReplace: false });
    fixture.detectChanges();
    footer()[1].click();
    footer()[0].click();
    expect(cancelled).toHaveBeenCalledOnce();
    expect(confirmed).not.toHaveBeenCalled();
  });

  it('retains the original opening when an authorized organizer extends the deadline', () => {
    fixture.componentRef.setInput('closedWindow', closedWindow);
    fixture.detectChanges();
    expect(footer()[1].disabled).toBe(true);
    const deadline = fixture.nativeElement.querySelector('[name="startBefore"]') as HTMLInputElement;
    deadline.value = '2099-01-02T10:00';
    deadline.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    fixture.componentRef.setInput('closedWindow', { ...closedWindow });
    fixture.detectChanges();
    footer()[1].click();
    expect(confirmed).toHaveBeenCalledWith({
      expectedVersion: 4,
      replacementSchedule: {
        mode: 'AT_OPENING', timeZoneId: 'UTC',
        opensAt: '2000-01-01T10:00:00+00:00', startBefore: '2099-01-02T10:00:00+00:00',
      },
    });
  });

  it('rounds legacy ticks up across the DST boundary before retaining a closed opening', () => {
    fixture.componentRef.setInput('closedWindow', {
      ...closedWindow,
      schedule: {
        ...closedWindow.schedule, timeZoneId: 'Europe/Brussels',
        opensAtUtc: '2024-03-31T00:59:59.0000001Z', startBeforeUtc: '2024-04-01T10:00:00Z',
      },
    });
    fixture.detectChanges();
    const deadline = fixture.nativeElement.querySelector('[name="startBefore"]') as HTMLInputElement;
    deadline.value = '2099-01-02T10:00';
    deadline.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    footer()[1].click();
    expect(confirmed).toHaveBeenCalledWith({
      expectedVersion: 4,
      replacementSchedule: {
        mode: 'AT_OPENING', timeZoneId: 'Europe/Brussels',
        opensAt: '2024-03-31T03:00:00+02:00', startBefore: '2099-01-02T10:00:00+01:00',
      },
    });
  });
});
