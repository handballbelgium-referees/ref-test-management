import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { describe, expect, it } from 'vitest';
import en from '../../../../../public/i18n/en.json';
import de from '../../../../../public/i18n/de.json';
import fr from '../../../../../public/i18n/fr.json';
import nl from '../../../../../public/i18n/nl.json';
import { MailStatus } from './mail-status';

describe('MailStatus', () => {
  it('keeps focus and hover independent and dismisses a mouse-only hint with Escape', () => {
    TestBed.configureTestingModule({ providers: [provideTranslateService()] });
    const fixture = TestBed.createComponent(MailStatus);
    const host: HTMLElement = fixture.nativeElement;
    fixture.componentRef.setInput('kind', 'invitation');
    fixture.componentRef.setInput('sent', true);
    fixture.detectChanges();
    const button = host.querySelector('button')!;
    const pointer = (type: string) => host.dispatchEvent(new PointerEvent(type, { pointerType: 'mouse' }));
    function visible() {
      fixture.detectChanges();
      return !!host.querySelector('span');
    }
    const escape = () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    pointer('pointerenter');
    expect(visible()).toBe(true);
    expect(document.activeElement).not.toBe(button);
    expect(escape()).toBe(false);
    expect(visible()).toBe(false);
    pointer('pointerleave');
    pointer('pointerenter');
    button.focus();
    pointer('pointerleave');
    expect(visible()).toBe(true);
    pointer('pointerenter');
    button.blur();
    expect(visible()).toBe(true);
    pointer('pointerleave');
    expect(visible()).toBe(false);
    button.click();
    expect(visible()).toBe(true);
    document.body.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }));
    expect(visible()).toBe(false);
    button.click();
    fixture.destroy();
    expect(escape()).toBe(true);
  });

  for (const [locale, copy] of Object.entries({ en, nl, fr, de })) {
    for (const kind of ['invitation', 'result'] as const) {
      it(locale + ' updates the ' + kind + ' icon and accessible name without exposing raw state', () => {
        TestBed.configureTestingModule({ providers: [provideTranslateService()] });
        const translate = TestBed.inject(TranslateService);
        translate.setTranslation(locale, copy);
        translate.use(locale);
        const fixture = TestBed.createComponent(MailStatus);
        const host: HTMLElement = fixture.nativeElement;
        fixture.componentRef.setInput('kind', kind);
        const cases = [
          [null, false, 'unknown'],
          [null, true, 'sent'],
          ['queued', false, 'pending'],
          ['processing', false, 'pending'],
          ['accepted', false, 'sent'],
          ['queued', true, 'resending'],
          ['processing', true, 'resending'],
          ['failed', true, 'failed'],
          ['cancelled', true, 'cancelled'],
          ['unknown', true, 'unknown'],
          ['unexpected', true, 'unknown'],
          ['', true, 'unknown'],
          ['accepted', true, 'sent'],
        ] as const;
        for (const [state, sent, label] of cases) {
          fixture.componentRef.setInput('sent', sent);
          fixture.componentRef.setInput('delivery', state === null ? null : { [kind]: state });
          fixture.detectChanges();
          const icon = host.querySelector('button')!;
          expect(icon.getAttribute('aria-label')).toBe(copy.mail_status[kind][label]);
          expect(icon.querySelector('svg')?.getAttribute('aria-hidden')).toBe('true');
          expect(host.textContent.trim()).toBe('');
          const path = icon.querySelector('path')?.getAttribute('d');
          if (label === 'sent') expect(path).toContain('3.707');
          if (label === 'pending' || label === 'resending') expect(path).toBe('M12 6v6l4 2');
          if (label === 'failed') expect(path).toContain('M12 3 2 21');
          if (label === 'cancelled') expect(path).toBe('M8 12h8');
          if (label === 'unknown') expect(path).toContain('M9 9');
          icon.click();
          fixture.detectChanges();
          expect(host.textContent.trim()).toBe(copy.mail_status[kind][label]);
          icon.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
          fixture.detectChanges();
          expect(host.textContent.trim()).toBe('');
        }
      });
    }
  }
});
