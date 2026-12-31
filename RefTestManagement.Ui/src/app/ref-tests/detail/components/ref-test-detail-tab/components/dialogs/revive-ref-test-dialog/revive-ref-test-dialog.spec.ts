import { signal } from '@angular/core';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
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

  const disabled = signal<string[]>([]);
  const features = { has: (action: string) => !disabled().includes(action) };
  beforeEach(() => {
    disabled.set([]);
    vi.clearAllMocks();
    TestBed.configureTestingModule({
      imports: [ReviveRefTestDialog],
      providers: [provideTranslateService({ fallbackLang: 'en' }), { provide: FeatureCapabilities, useValue: features }],
    });
    fixture = TestBed.createComponent(ReviveRefTestDialog);
    fixture.componentRef.setInput('show', true);
    fixture.componentRef.setInput('loading', false);
    fixture.componentRef.setInput('bannerManager', new IsolatedBannerManager());
    fixture.componentInstance['confirm'].subscribe(confirmed);
    fixture.componentInstance['cancel'].subscribe(cancelled);
    fixture.detectChanges();
  });

  it('blocks stale revivals and preserves mandatory security rotation without the discretionary switch', () => {
    fixture.componentRef.setInput('invitationSent', true);
    disabled.set(['DispatchInvitations']);
    fixture.detectChanges();
    footer()[1].click();
    disabled.set(['Revive']);
    fixture.detectChanges();
    footer()[1].click();
    expect(confirmed).not.toHaveBeenCalled();
    disabled.set(['RotateLink', 'RequestInvitations']);
    fixture.detectChanges();
    footer()[1].click();
    expect(confirmed).toHaveBeenCalledOnce();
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

  function changeDeadline(): void {
    const picker = fixture.nativeElement.querySelector('app-datetime-picker[data-field=startBefore]') as HTMLElement;
    for (const [selector, value] of [['app-datepicker', '02/01/2099'], ['app-time-picker', '10:00']]) {
      const input = picker.querySelector<HTMLInputElement>(selector + ' input')!;
      input.value = value;
      input.dispatchEvent(new Event('input'));
      input.dispatchEvent(new Event('blur'));
      fixture.detectChanges();
    }
  }

  it('retains the original opening when an authorized organizer extends the deadline', () => {
    fixture.componentRef.setInput('closedWindow', closedWindow);
    fixture.detectChanges();
    expect(footer()[1].disabled).toBe(true);
    changeDeadline();
    fixture.componentRef.setInput('closedWindow', { ...closedWindow });
    fixture.detectChanges();
    footer()[1].click();
    expect(confirmed).toHaveBeenCalledWith({
      expectedVersion: 4,
      replacementSchedule: {
        mode: 'AT_OPENING', timeZoneId: 'Europe/Brussels',
        opensAt: '2000-01-01T11:00:00+01:00', startBefore: '2099-01-02T10:00:00+01:00',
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
    changeDeadline();
    footer()[1].click();
    expect(confirmed).toHaveBeenCalledWith({
      expectedVersion: 4,
      replacementSchedule: {
        mode: 'AT_OPENING', timeZoneId: 'Europe/Brussels',
        opensAt: '2024-03-31T03:00:00+02:00', startBefore: '2099-01-02T10:00:00+01:00',
      },
    });
  });

  it('requires explicit consent before reviving a participant in a closed sitting', () => {
    fixture.componentRef.setInput('closedWindow', closedWindow);
    fixture.detectChanges();
    changeDeadline();
    footer()[1].click();
    const request = confirmed.mock.calls[0][0];
    fixture.componentRef.setInput('reopening', { request, fingerprint: 'closed', answerKeyExposed: false });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('publicationWarnings.reopen');
    expect(fixture.nativeElement.textContent).not.toContain('publicationWarnings.exposed');
    footer()[1].click();
    expect(confirmed).toHaveBeenCalledOnce();
    fixture.nativeElement.querySelector('label > input[type=checkbox]').click();
    fixture.detectChanges();
    footer()[1].click();
    expect(confirmed).toHaveBeenLastCalledWith({ ...request, acknowledgeReopening: true, reopeningFingerprint: 'closed' });
  });
});
