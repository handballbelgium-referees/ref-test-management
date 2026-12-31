import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it } from 'vitest';
import type { ApplicationSettingChangeInput, SettingId } from '../../../graphql/generated';
import { SettingField } from './setting-field';
import type { SettingEntry } from './settings-catalog';

const value = { number: null, flag: true, mode: null, languages: null };
const entry: SettingEntry = {
  feature: null,
  key: 'Demo:Enabled', id: 'NEGATIVE_SCORE', group: 'Demo', kind: 'BOOLEAN', access: 'LIVE',
  consumer: 'API', minimum: null, maximum: null, unit: null, impact: 'NEW_EXAMS',
  source: 'ENVIRONMENT', inheritedSource: 'ENVIRONMENT', hasOverride: false, effective: value, inherited: value,
};
const hosts = { canEdit: true, drift: false, expected: 1, reporting: 1, workers: 1, appliedWorkers: 1,
    activeBatchSize: 10, activePollingIntervalSeconds: 5, pendingRestart: false };

function setup(row: SettingEntry, editable = true, requiredLanguage = 'en') {
  TestBed.configureTestingModule({ imports: [SettingField], providers: [provideTranslateService()] });
  const fixture = TestBed.createComponent(SettingField);
  fixture.componentRef.setInput('entry', row);
  fixture.componentRef.setInput('hosts', hosts);
  fixture.componentRef.setInput('editable', editable);
  fixture.componentRef.setInput('requiredLanguage', requiredLanguage);
  const changes: (ApplicationSettingChangeInput | null)[] = [];
  fixture.componentInstance.edited.subscribe(change => {
    changes.push(change);
    fixture.componentRef.setInput('change', change ?? undefined);
  });
  fixture.detectChanges();
  const root = fixture.nativeElement as HTMLElement;
  const click = (selector: string) => {
    root.querySelector<HTMLElement>(selector)!.click();
    fixture.detectChanges();
  };
  const fill = (selector: string, value: string) => {
    const input = root.querySelector<HTMLInputElement | HTMLSelectElement>(selector)!;
    input.value = value;
    input.dispatchEvent(new Event(input.tagName === 'SELECT' ? 'change' : 'input'));
    fixture.detectChanges();
  };
  return { fixture, root, changes, click, fill };
}

function render(row: SettingEntry) {
  return setup(row, false).root;
}

describe('SettingField', () => {
  it('distinguishes an enabled but blocked feature from a locked field', () => {
    const row: SettingEntry = {
      ...entry, key: 'Features:CreateBatch', impact: 'FEATURE', group: 'Features', id: 'FEATURE_CREATE_BATCH',
      feature: {
        subgroup: 'Creation', configured: true, available: false, timing: 'CREATION', existing: 'KEEP_COMMITMENTS',
        queue: 'UNCHANGED', queueId: null, blockedBy: ['FEATURE_CREATE_STANDALONE'],
        requires: ['FEATURE_CREATE_STANDALONE'], anyOf: [],
      },
    };
    const { root, click, changes } = setup(row);
    expect(root.querySelector('summary')?.textContent).toContain('settingsFeatures.blocked');
    click('summary');
    const control = root.querySelector<HTMLInputElement>('input[type=checkbox]')!;
    expect(control.checked).toBe(true);
    expect(control.labels?.[0].textContent).toContain('settingsCatalog.label.Features_CreateBatch');
    click('input[type=checkbox]');
    expect(changes).toEqual([{ id: row.id, operation: 'SET', flag: false }]);
    expect(root.querySelector('summary')?.textContent).toContain('settings.field.draft');
  });

  it('keeps details collapsed and warns about a hidden saved value under a lock', () => {
    const root = render({ ...entry, hasOverride: true, source: 'LOCKED' });
    const details = root.querySelector('details')!;
    expect(details.open).toBe(false);
    details.querySelector('summary')!.click();
    expect(details.open).toBe(true);
    expect(root.textContent).toContain('settings.shadowed');
    expect(root.querySelector('input,button')).toBeNull();
  });

  it('withholds secret values and paths even if the response carries unexpected data', () => {
    const raw = { ...value, flag: null, languages: ['private-canary'] };
    const root = render({ ...entry, id: null, key: 'Hidden:Path', access: 'SECRET', source: null,
      kind: 'READ_ONLY', effective: raw, inherited: raw });
    expect(root.innerHTML).not.toContain('private-canary');
    expect(root.innerHTML).not.toContain('Hidden:Path');
    expect(root.textContent).toContain('settingsCatalog.access.SECRET');
  });

  it('separates the observed worker batch size from the desired value', () => {
    const number = { ...value, number: 12, flag: null };
    const root = render({ ...entry, access: 'RESTART', kind: 'NUMBER', id: 'BATCH_SIZE', effective: number });
    expect(root.querySelector('summary')!.textContent).toContain('12');
    expect(root.textContent).toContain('10');
  });

  it('hides controls for deployment locks even for editors and removes controls on grant loss', () => {
    const { fixture, root } = setup({ ...entry, hasOverride: true, source: 'LOCKED' });
    expect(root.querySelector('input,button,select')).toBeNull();
    fixture.componentRef.setInput('entry', entry);
    fixture.detectChanges();
    expect(root.querySelector('input')).not.toBeNull();
    fixture.componentRef.setInput('editable', false);
    fixture.detectChanges();
    expect(root.querySelector('input,button,select')).toBeNull();
  });

  it('edits an additional Boolean group and distinguishes keeping the inherited value from discarding', () => {
    const { root, click, changes } = setup(entry);
    click('summary');
    click('[data-action="pin"]');
    expect(changes.at(-1)).toEqual({ id: entry.id, operation: 'SET', flag: true });
    expect(root.textContent).toContain('settings.field.pinned');
    click('input');
    expect(changes.at(-1)).toEqual({ id: entry.id, operation: 'SET', flag: false });
    expect(root.querySelector('summary')!.textContent).toContain('settingsCatalog.boolean.false');
    click('[data-action="discard"]');
    expect(changes.at(-1)).toBeNull();
    expect(root.querySelector('input')!.checked).toBe(true);
    expect(root.querySelector('summary')!.textContent).not.toContain('settings.field.draft');
  });

  it('restores a saved override to the inherited value and allows undo before confirmation', () => {
    const { click, root, changes } = setup({
      ...entry, source: 'SAVED', hasOverride: true, inherited: { ...value, flag: false },
    });
    click('summary');
    click('[data-action="restore"]');
    expect(changes.at(-1)).toEqual({ id: entry.id, operation: 'RESET' });
    expect(root.querySelector('input')!.checked).toBe(false);
    expect(root.querySelector('summary')!.textContent).toContain('settings.field.restored');
    click('[data-action="discard"]');
    expect(changes.at(-1)).toBeNull();
    expect(root.querySelector('input')!.checked).toBe(true);
  });

  it('reorders languages, appends enabled options and preserves the required language', () => {
    const original = ['fr', 'nl'];
    const { click, root, changes } = setup({
      ...entry, id: 'ENABLED_LANGUAGES', kind: 'LANGUAGES', effective: { ...value, flag: null, languages: original },
    }, true, 'nl');
    click('summary');
    click('li:first-child button:last-child');
    expect(changes.at(-1)?.languages).toEqual(['nl', 'fr']);
    expect(original).toEqual(['fr', 'nl']);
    click('#setting-ENABLED_LANGUAGES-fr');
    expect(changes.at(-1)?.languages).toEqual(['nl']);
    expect(root.querySelector<HTMLInputElement>('#setting-ENABLED_LANGUAGES-nl')!.disabled).toBe(true);
    click('#setting-ENABLED_LANGUAGES-de');
    expect(changes.at(-1)?.languages).toEqual(['nl', 'de']);
    expect(root.querySelector<HTMLInputElement>('#setting-ENABLED_LANGUAGES-nl')!.disabled).toBe(true);
  });

  it('preserves duration parts while correcting an empty or out-of-range part', () => {
    const { fill, root, changes } = setup({
      ...entry, id: 'EXPIRATION_IF_NOT_STARTED', kind: 'NUMBER', unit: 'seconds',
      effective: { ...value, flag: null, number: 90123 },
    });
    expect(Array.from(root.querySelectorAll('input'), input => input.value)).toEqual(['1', '1', '2', '3']);
    const field = '#setting-EXPIRATION_IF_NOT_STARTED-';
    fill(field + 'hours', '');
    expect(changes.at(-1)?.number).toBeNull();
    fill(field + 'hours', '24');
    expect(changes.at(-1)?.number).toBeNull();
    fill(field + 'hours', '2');
    expect(changes.at(-1)?.number).toBe(93723);
    fill(field + 'seconds', '0');
    expect(changes.at(-1)?.number).toBe(93720);
  });

  it.each([
    ['PASSING_PERCENTAGE', 0, 100], ['SCHEDULED_DELAY_MINUTES', 0, 2147483647],
    ['BATCH_SIZE', 1, 100], ['POLLING_INTERVAL_SECONDS', 1, 60],
  ] as const)('uses the supplied numeric bounds and reports invalid %s edits', (id, minimum, maximum) => {
    const { root, fill, fixture, changes } = setup({
      ...entry, id, minimum, maximum, kind: 'NUMBER', access: minimum === 1 ? 'RESTART' : 'LIVE',
      effective: { ...value, flag: null, number: 10 },
    });
    const input = root.querySelector('input')!;
    expect(input.min).toBe(String(minimum));
    expect(input.max).toBe(String(maximum));
    fill('input', '');
    expect(changes.at(-1)?.number).toBeNull();
    fixture.componentRef.setInput('issue', 'settings.invalid');
    fixture.detectChanges();
    expect(input.getAttribute('aria-invalid')).toBe('true');
    expect(input.getAttribute('aria-describedby')).toBe(root.querySelector('[role=alert]')!.id);
    fill('input', String(minimum));
    expect(changes.at(-1)).toEqual({ id, operation: 'SET', number: minimum });
  });

  it.each(['IN_CORRECT', 'NOT_ANSWERED'] as const)('restricts %s to the two penalty choices', id => {
    const { root, fill, changes } = setup({
      ...entry, id, kind: 'NUMBER', effective: { ...value, flag: null, number: 0 },
    });
    expect(Array.from(root.querySelectorAll('option'), option => option.value)).toEqual(['0', '-1']);
    fill('select', '-1');
    expect(changes.at(-1)).toEqual({ id, operation: 'SET', number: -1 });
  });

  it.each<[SettingId, string[]]>([
    ['STANDALONE_SCORE', ['IMMEDIATE', 'MANUAL']],
    ['STANDALONE_REVIEW', ['IMMEDIATE', 'MANUAL']],
    ['SESSION_SCORE', ['IMMEDIATE', 'SESSION_CLOSE', 'MANUAL']],
    ['SESSION_REVIEW', ['SESSION_CLOSE', 'MANUAL']],
  ])('offers only supported %s release choices', (id, choices) => {
    const { root, fill, changes } = setup({
      ...entry, id, kind: 'PUBLICATION', effective: { ...value, flag: null, mode: 'MANUAL' },
    });
    expect(Array.from(root.querySelectorAll('option'), option => option.value)).toEqual(choices);
    expect(root.querySelector('select')!.value).toBe('MANUAL');
    fill('select', choices[0]);
    expect(changes.at(-1)).toEqual({ id, operation: 'SET', mode: choices[0] });
  });
});
