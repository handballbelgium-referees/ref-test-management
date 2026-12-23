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

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [ResetRefTestDialog],
      providers: [provideTranslateService({ fallbackLang: 'en' })],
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
  });});
