import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import en from '../../../../../../../../../public/i18n/en.json';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { ExtendTimeDialog } from './extend-time-dialog';

function render() {
  TestBed.configureTestingModule({ providers: [provideTranslateService({ fallbackLang: 'en' })] });
  const translate = TestBed.inject(TranslateService);
  translate.setTranslation('en', en);
  translate.use('en');
  const fixture = TestBed.createComponent(ExtendTimeDialog);
  const host: HTMLElement = fixture.nativeElement;
  const set = (key: string, value: unknown) => fixture.componentRef.setInput(key, value);
  set('bannerManager', new IsolatedBannerManager());
  set('show', true);
  set('loading', false);
  set('initialData', { id: 'one', maxTimeInMinutes: 30 });
  fixture.detectChanges();
  const confirm = vi.fn();
  const cancel = vi.fn();
  fixture.componentInstance['confirm'].subscribe(confirm);
  fixture.componentInstance['cancel'].subscribe(cancel);
  function edit(value: string) {
    const input = host.querySelector('input')!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }
  return {
    text: () => host.textContent.replace(/\s+/g, ' '),
    save: () => host.querySelectorAll('button')[1],
    close: () => host.querySelector('button')!.click(),
    refresh: (key: string, value: unknown) => {
      set(key, value);
      fixture.detectChanges();
    },
    edit, confirm, cancel,
  };
}

describe('ExtendTimeDialog', () => {
  it('updates both numeric limits and resets edits for a new opening or assessment', () => {
    const view = render();
    expect(view.text()).toContain('Current time limit: 30 minutes');
    expect(view.text()).toContain('New time limit: 45 minutes');
    view.edit('5');
    expect(view.text()).toContain('New time limit: 35 minutes');
    view.close();
    expect(view.cancel).toHaveBeenCalledOnce();
    expect(view.confirm).not.toHaveBeenCalled();
    view.refresh('show', false);
    view.refresh('show', true);
    expect(view.text()).toContain('New time limit: 45 minutes');
    view.refresh('initialData', { id: 'two', maxTimeInMinutes: 45 });
    expect(view.text()).toContain('New time limit: 60 minutes');
    view.save().click();
    view.refresh('loading', true);
    view.save().click();
    expect(view.confirm).toHaveBeenCalledExactlyOnceWith({ id: 'two', additionalMinutes: 15 });
  });

  it.each(['', '0', '-1', '1.5'])('does not propose or emit an invalid extension (%s)', value => {
    const view = render();
    view.edit(value);
    expect(view.save().disabled).toBe(true);
    expect(view.text()).not.toContain('New time limit');
    view.save().click();
    expect(view.confirm).not.toHaveBeenCalled();
  });
});

it('allows exactly 24 hours and rejects any further extension or overflow', () => {
  const view = render();
  view.edit('2147483647');
  expect(view.save().disabled).toBe(true);
  view.refresh('initialData', {id: 'one', maxTimeInMinutes: 1439});
  view.edit('1');
  expect(view.text()).toContain('New time limit: 1440 minutes');
  expect(view.save().disabled).toBe(false);
  view.edit('2');
  expect(view.save().disabled).toBe(true);
  view.refresh('initialData', {id: 'one', maxTimeInMinutes: 1440});
  view.edit('1');
  view.save().click();
  expect(view.confirm).not.toHaveBeenCalled();
});
