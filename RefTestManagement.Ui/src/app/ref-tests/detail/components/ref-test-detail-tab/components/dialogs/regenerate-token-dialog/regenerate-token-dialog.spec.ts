import { signal } from '@angular/core';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { RegenerateTokenDialog } from './regenerate-token-dialog';

describe('RegenerateTokenDialog', () => {
  let fixture: ComponentFixture<RegenerateTokenDialog>;
  let bannerManager: IsolatedBannerManager;
  let confirmed: ReturnType<typeof vi.fn<(v: unknown) => void>>;
  let cancelled: ReturnType<typeof vi.fn<() => void>>;

  const disabled = signal<string[]>([]);
  const features = { has: (action: string) => !disabled().includes(action) };
  beforeEach(() => {
    disabled.set([]);
    TestBed.configureTestingModule({
      imports: [RegenerateTokenDialog],
      providers: [provideTranslateService({ fallbackLang: 'en' }), { provide: FeatureCapabilities, useValue: features }],
    });
    bannerManager = new IsolatedBannerManager();
    fixture = TestBed.createComponent(RegenerateTokenDialog);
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

  it.each(['RotateLink', 'DispatchInvitations', 'RequestInvitations'])('protects the delivered link on loss of %s', action => {
    fixture.componentRef.setInput('invitationSent', true);
    disabled.set([action]);
    fixture.detectChanges();
    expect(footerButtons()[1].disabled).toBe(true);
    fixture.componentInstance['submit']();
    expect(confirmed).not.toHaveBeenCalled();
  });

  function footerButtons(): HTMLButtonElement[] {
    return Array.from(
      fixture.nativeElement.querySelectorAll('[role="dialog"] > div:last-child button'),
    );
  }

  it('emits confirm when the confirm button is clicked', () => {
    footerButtons()[1].click();
    expect(confirmed).toHaveBeenCalledOnce();
    expect(confirmed).toHaveBeenCalledWith(undefined);
    expect(cancelled).not.toHaveBeenCalled();
  });

  it('emits cancel without confirming when cancel is clicked', () => {
    footerButtons()[0].click();
    expect(cancelled).toHaveBeenCalledOnce();
    expect(confirmed).not.toHaveBeenCalled();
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
});
