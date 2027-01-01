import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import { serverReview, type RosterDraft, type RosterSelection } from './roster-draft';
import { RosterPreview } from './roster-preview';

describe('RosterPreview', () => {
  const first = { key: 'a', position: 1, firstName: 'Test A', lastName: 'Fixture', email: 'a@example.invalid' };
  const second = { ...first, key: 'b', position: 4, source: 'Test source', firstName: 'Test B' };
  const shared = { rows: [first, second], capacity: 200 };

  function render(draft: RosterDraft = shared) {
    TestBed.configureTestingModule({
      imports: [RosterPreview], providers: [provideTranslateService({ fallbackLang: 'en' })],
    });
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('en', { roster: {
      row: 'Row {{number}}', range: '{{first}} to {{last}} of {{total}}',
      ROSTER_SHARED_MAILBOX: 'Shared address for rows {{rows}}',
    } });
    translate.use('en');
    const fixture = TestBed.createComponent(RosterPreview);
    fixture.componentRef.setInput('draft', draft);
    const apply = vi.fn<(selection: RosterSelection) => void>();
    const cancel = vi.fn();
    fixture.componentInstance.apply.subscribe(apply);
    fixture.componentInstance.cancel.subscribe(cancel);
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const button = (action: string, index = 0) =>
      host.querySelectorAll<HTMLButtonElement>('[data-action="' + action + '"]')[index];
    function click(action: string, index = 0) {
      button(action, index).click();
      fixture.detectChanges();
    }
    function edit(field: string, index: number, value: string) {
      const input = host.querySelector<HTMLInputElement>('input[id$="-' + field + '-' + index + '"]')!;
      input.value = value;
      input.dispatchEvent(new Event('input', { bubbles: true }));
      fixture.detectChanges();
    }
    const checks = () => Array.from(host.querySelectorAll<HTMLInputElement>('input[type=checkbox]'));
    const totals = () => Array.from(host.querySelectorAll('dd'), element => Number(element.textContent));
    return { fixture, host, apply, cancel, button, click, edit, checks, totals };
  }

  it('associates the warning with the whole conflict and expires acknowledgement after an edit or skip', () => {
    const { fixture, checks, host, button, click, edit, totals } = render();
    expect(host.querySelector('[role=status]')?.getAttribute('aria-live')).toBe('polite');
    expect(host.querySelectorAll('h4')[1].textContent).toContain('Test source 4');
    expect(totals()).toEqual([0, 0, 2, 0]);
    expect(button('apply').disabled).toBe(true);
    const description = checks()[0].getAttribute('aria-describedby');
    expect(host.querySelector('#' + description)?.textContent).toContain('Shared address for rows 1, 2');
    checks()[0].click();
    fixture.detectChanges();
    expect(checks().every(checkbox => checkbox.checked)).toBe(true);
    expect(button('apply').disabled).toBe(false);
    edit('firstName', 1, 'Corrected');
    edit('firstName', 1, second.firstName);
    expect(checks().every(checkbox => !checkbox.checked)).toBe(true);
    checks()[1].click();
    fixture.detectChanges();
    click('skip');
    expect(totals()).toEqual([1, 0, 0, 1]);
    click('skip');
    expect(totals()).toEqual([0, 0, 2, 0]);
  });

  it('allows corrections in both sources and emits only the replacement in original order', () => {
    const { button, click, edit, apply, cancel, totals, host } = render();
    edit('firstName', 0, '  Updated  ');
    edit('email', 1, 'bad');
    expect(totals()).toEqual([1, 1, 0, 0]);
    expect(host.querySelector('input[type=email][aria-invalid=true]')).toBeTruthy();
    expect(button('apply').disabled).toBe(true);
    edit('email', 1, 'updated@example.invalid');
    click('apply');
    expect(apply).toHaveBeenCalledOnce();
    expect(apply.mock.calls[0][0].rows).toEqual([
      { ...first, firstName: 'Updated' }, { ...second, email: 'updated@example.invalid' },
    ]);
    expect(cancel).not.toHaveBeenCalled();
    expect(first.firstName).toBe('Test A');
    expect(second.email).toBe(first.email);
  });

  it('cancels by button or Escape, including after skipping an incoming row', () => {
    const { click, edit, host, cancel, apply } = render();
    edit('lastName', 0, 'Uncommitted');
    click('skip', 1);
    click('cancel');
    const event = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    host.querySelector('input')!.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
    expect(cancel).toHaveBeenCalledTimes(2);
    expect(apply).not.toHaveBeenCalled();
    expect(first.lastName).toBe('Fixture');
  });

  it('clears decisions, edits and skips when the caller provides a new snapshot', () => {
    const { fixture, click, edit, button, totals, host, checks, cancel, apply } = render();
    checks()[0].click();
    fixture.detectChanges();
    edit('firstName', 1, 'Another value');
    click('skip');
    fixture.componentRef.setInput('draft', { ...shared });
    fixture.detectChanges();
    expect(totals()).toEqual([0, 0, 2, 0]);
    expect(host.querySelector<HTMLInputElement>('input[id$="-firstName-1"]')?.value).toBe(second.firstName);
    fixture.componentRef.setInput('busy', true);
    fixture.detectChanges();
    expect(button('cancel').disabled).toBe(true);
    expect(host.querySelector('fieldset')?.disabled).toBe(true);
    host.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(cancel).not.toHaveBeenCalled();
    expect(apply).not.toHaveBeenCalled();
  });

  it('checks unloaded rows before applying and moves keyboard focus to the page heading', () => {
    const rows = Array.from({ length: 11 }, (_, i) => ({
      ...first, key: String(i), position: i + 1, firstName: 'Test ' + i,
      email: i === 10 ? '' : i + '@example.invalid',
    }));
    const { host, click, button, totals, apply } = render({ rows, capacity: 10 });
    expect(host.querySelectorAll('app-ref-test-user-list-item')).toHaveLength(10);
    expect(totals()).toEqual([10, 1, 0, 0]);
    expect(button('apply').disabled).toBe(true);
    click('next');
    expect(host.querySelector('[role=status]')?.textContent).toContain('11 to 11 of 11');
    expect(document.activeElement).toBe(host.querySelector('h3'));
    click('skip');
    click('previous');
    expect(totals()).toEqual([10, 0, 0, 1]);
    click('apply');
    expect(apply.mock.calls[0][0].rows).toHaveLength(10);
  });

  it('shows server-only conflicts and requires an explicit new decision', () => {
    const rows = [first, { ...second, email: 'b@example.invalid' }];
    const server = serverReview(rows, [{ code: 'ROSTER_NAMESAKE', keys: ['a', 'b'] }]);
    const { totals, checks, click, fixture, apply } = render({ rows, server, capacity: 2 });
    expect(totals()).toEqual([0, 0, 2, 0]);
    checks()[0].click();
    fixture.detectChanges();
    click('apply');
    expect(apply.mock.calls[0][0].resolutions.map(value => value.code)).toEqual(['ROSTER_NAMESAKE']);
  });
});
