import { signal } from '@angular/core';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { ResetRefTestDialog } from './reset-ref-test-dialog';

describe('ResetRefTestDialog', () => {
  let fixture: ComponentFixture<ResetRefTestDialog>;
  let bannerManager: IsolatedBannerManager;
  let confirmed: ReturnType<typeof vi.fn<(v: unknown) => void>>;
  let cancelled: ReturnType<typeof vi.fn<() => void>>;

  const disabled = signal<string[]>([]);
  const features = { has: (action: string) => !disabled().includes(action) };
  beforeEach(() => {
    disabled.set([]);
    TestBed.configureTestingModule({
      imports: [ResetRefTestDialog],
      providers: [provideTranslateService({ fallbackLang: 'en' }), { provide: FeatureCapabilities, useValue: features }],
    });
    bannerManager = new IsolatedBannerManager();
    fixture = TestBed.createComponent(ResetRefTestDialog);
    fixture.componentRef.setInput('show', true);
    fixture.componentRef.setInput('loading', false);
    fixture.componentRef.setInput('bannerManager', bannerManager);
    confirmed = vi.fn<(v: unknown) => void>();
    cancelled = vi.fn<() => void>();
    const outputs = fixture.componentInstance as unknown as {
      confirm: { subscribe(fn: (v: unknown) => void): void };
      cancel: { subscribe(fn: () => void): void };
    };
    outputs.confirm.subscribe(confirmed);
    outputs.cancel.subscribe(cancelled);
    fixture.detectChanges();
  });

  afterEach(() => {
    document.body.style.overflow = '';
    TestBed.resetTestingModule();
  });

  it('does not silently upgrade an open soft reset when it is disabled', () => {
    disabled.set(['SoftReset']);
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('#resetTypeSoft')).toBeNull();
    footerButtons()[1].click();
    expect(confirmed).not.toHaveBeenCalled();
    fixture.nativeElement.querySelector('#resetTypeHard').click();
    disabled.set(['SoftReset', 'RotateLink']);
    fixture.detectChanges();
    footerButtons()[1].click();
    expect(confirmed).toHaveBeenCalledWith({ resetType: 'HARD', regenerateToken: true });
  });

  it('keeps the existing link for a soft reset during a delivery pause', () => {
    fixture.componentRef.setInput('invitationSent', true);
    disabled.set(['DispatchInvitations']);
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('#resetTypeHard')).toBeNull();
    expect(fixture.nativeElement.querySelector('#regenerateToken')).toBeNull();
    footerButtons()[1].click();
    expect(confirmed).toHaveBeenCalledWith({ resetType: 'SOFT', regenerateToken: false });
  });

  function footerButtons(): HTMLButtonElement[] {
    return Array.from(
      fixture.nativeElement.querySelectorAll('[role="dialog"] > div:last-child button'),
    );
  }

  it('emits confirm when the confirm button is clicked', () => {
    footerButtons()[1].click();
    expect(confirmed).toHaveBeenCalledOnce();
    expect(confirmed).toHaveBeenCalledWith({ resetType: 'SOFT', regenerateToken: false });
    expect(cancelled).not.toHaveBeenCalled();
  });

  it('emits cancel without confirming when cancel is clicked', () => {
    footerButtons()[0].click();
    expect(cancelled).toHaveBeenCalledOnce();
    expect(confirmed).not.toHaveBeenCalled();
  });

  it('preserves a published attempt and explains how to offer another attempt', () => {
    fixture.componentRef.setInput('published', true);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('publicationWarnings.published');
    footerButtons()[1].click();
    expect(confirmed).not.toHaveBeenCalled();
    footerButtons()[0].click();
    expect(cancelled).toHaveBeenCalledOnce();
  });

  it('binds the acknowledgement to the reviewed reset options and drops it on edit', () => {
    fixture.componentRef.setInput('closedWindow', {
      canReplace: true, version: 3, durationMinutes: 30,
      schedule: { mode: 'DISABLED', timeZoneId: 'Europe/Brussels', opensAtUtc: '2000-01-01T10:00:00Z',
        startBeforeUtc: '2099-01-02T10:00:00Z', invitationAtUtc: null, validitySeconds: null },
    });
    fixture.detectChanges();
    footerButtons()[1].click();
    const request = confirmed.mock.calls[0][0] as object;
    fixture.componentRef.setInput('reopening', { request, fingerprint: 'review', answerKeyExposed: true });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('publicationWarnings.exposed');
    footerButtons()[1].click();
    expect(confirmed).toHaveBeenCalledOnce();
    fixture.nativeElement.querySelector('label > input[type=checkbox]').click();
    fixture.detectChanges();
    footerButtons()[1].click();
    expect(confirmed).toHaveBeenLastCalledWith({
      ...request, acknowledgeReopening: true, reopeningFingerprint: 'review',
    });
    fixture.nativeElement.querySelector('#resetTypeHard').click();
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).not.toContain('publicationWarnings.exposed');
    footerButtons()[1].click();
    expect(confirmed.mock.calls[2][0]).not.toHaveProperty('reopeningFingerprint');
  });

  it('shows an error raised by the parent through the banner manager', async () => {
    bannerManager.error('Operation failed');
    fixture.detectChanges();
    await fixture.whenStable();
    expect(fixture.nativeElement.textContent).toContain('Operation failed');
  });

  it('disables actions while the operation is running', () => {
    fixture.componentRef.setInput('loading', true);
    fixture.detectChanges();
    expect(footerButtons().every((b) => b.disabled)).toBe(true);
  });

  it('emits the hard reset options with token regeneration enforced', async () => {
    (fixture.nativeElement.querySelector('#resetTypeHard') as HTMLInputElement).click();
    fixture.detectChanges();
    await fixture.whenStable();
    footerButtons()[1].click();
    expect(confirmed).toHaveBeenCalledWith({ resetType: 'HARD', regenerateToken: true });
  });

  it('blocks a reset of a closed test without permission to replace its window', () => {
    fixture.componentRef.setInput('closedWindow', {
      canReplace: false, version: 3, durationMinutes: 30,
      schedule: { mode: 'DISABLED', timeZoneId: 'UTC', opensAtUtc: '2000-01-01T10:00:00Z',
        startBeforeUtc: '2000-01-02T10:00:00Z', invitationAtUtc: null, validitySeconds: 86400 },
    });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('scheduleEdit.noReplacement');
    expect(fixture.nativeElement.querySelector('app-exam-schedule')).toBeNull();
    footerButtons()[1].click();
    expect(confirmed).not.toHaveBeenCalled();
  });

  it('submits the current version and replacement together with the original reset options', () => {
    fixture.componentRef.setInput('closedWindow', {
      canReplace: true, version: 3, durationMinutes: 30,
      schedule: { mode: 'DISABLED', timeZoneId: 'UTC', opensAtUtc: '2000-01-01T10:00:00Z',
        startBeforeUtc: '2000-01-02T10:00:00Z', invitationAtUtc: null, validitySeconds: 86400 },
    });
    fixture.detectChanges();
    expect(footerButtons()[1].disabled).toBe(true);
    const opening = fixture.nativeElement.querySelector('[name="opening"]') as HTMLSelectElement;
    opening.value = 'now';
    opening.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    footerButtons()[1].click();
    expect(confirmed).toHaveBeenCalledWith({
      resetType: 'SOFT', regenerateToken: false, expectedVersion: 3,
      replacementSchedule: { mode: 'DISABLED', timeZoneId: 'Europe/Brussels', validity: 'PT86400S' },
    });
  });
});
