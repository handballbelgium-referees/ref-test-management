import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import { DatetimePicker } from './datetime-picker';

describe('DatetimePicker', () => {
  async function render(value: string, seconds = false) {
    TestBed.configureTestingModule({
      imports: [DatetimePicker],
      providers: [provideTranslateService({ fallbackLang: 'en' })],
    });
    const fixture = TestBed.createComponent(DatetimePicker);
    fixture.componentRef.setInput('value', value);
    if (seconds) fixture.componentRef.setInput('secondsLabel', 'Opening seconds');
    const changed = vi.fn((next: string) => fixture.componentRef.setInput('value', next));
    fixture.componentInstance.valueChange.subscribe(changed);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const date = host.querySelector<HTMLInputElement>('app-datepicker input')!;
    const time = host.querySelector<HTMLInputElement>('app-time-picker input')!;
    const second = host.querySelector('select');
    return { fixture, host, date, time, second, changed };
  }

  it('keeps minute precision by default and interprets date-only values as local days', async () => {
    const { date, time, second, changed } = await render('2027-01-03T11:15');
    expect(date.value).toBe('03/01/2027');
    expect(second).toBeNull();
    time.value = '0924';
    time.dispatchEvent(new Event('blur'));
    expect(changed).toHaveBeenCalledWith('2027-01-03T09:24');
  });

  it('retains seconds across date and clock edits, ignores unchanged blur and clears both parts', async () => {
    const { fixture, host, date, time, second, changed } = await render('2027-10-31T02:25:39', true);
    expect(second?.value).toBe('39');
    time.dispatchEvent(new Event('blur'));
    expect(changed).not.toHaveBeenCalled();
    date.value = '01/11/2027';
    date.dispatchEvent(new Event('blur'));
    await fixture.whenStable();
    expect(changed).toHaveBeenLastCalledWith('2027-11-01T02:25:39');
    time.value = '14:29';
    time.dispatchEvent(new Event('blur'));
    await fixture.whenStable();
    expect(changed).toHaveBeenLastCalledWith('2027-11-01T14:29:39');
    second!.value = '04';
    second!.dispatchEvent(new Event('change'));
    await fixture.whenStable();
    expect(changed).toHaveBeenLastCalledWith('2027-11-01T14:29:04');
    fixture.componentRef.setInput('value', '');
    await fixture.whenStable();
    expect(date.value).toBe('');
    expect(host.querySelector('app-time-picker')).toBeNull();
  });

  it('commits typed edits on Enter before the form can submit stale values', async () => {
    const { fixture, date, time, changed } = await render('2027-01-03T11:15:29', true);
    for (const [input, text] of [[date, '04/01/2027'], [time, '10:54']] as const) {
      input.focus();
      input.value = text;
      input.dispatchEvent(new Event('input'));
      const enter = new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true });
      input.dispatchEvent(enter);
      await fixture.whenStable();
      expect(enter.defaultPrevented).toBe(true);
      expect(input.getAttribute('aria-expanded')).toBe('false');
    }
    expect(changed).toHaveBeenLastCalledWith('2027-01-04T10:54:29');
  });

  it('consumes Escape only while the inner picker is open', async () => {
    const { fixture, host, date, time } = await render('2027-01-03T11:15');
    const outer = vi.fn();
    host.addEventListener('keydown', outer);
    for (const control of [date, time]) {
      outer.mockClear();
      control.focus();
      await fixture.whenStable();
      expect(control.getAttribute('aria-expanded')).toBe('true');
      control.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      await fixture.whenStable();
      expect(outer).not.toHaveBeenCalled();
      expect(control.getAttribute('aria-expanded')).toBe('false');
      expect(document.activeElement).toBe(control);
      control.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      expect(outer).toHaveBeenCalledOnce();
    }
  });
});
