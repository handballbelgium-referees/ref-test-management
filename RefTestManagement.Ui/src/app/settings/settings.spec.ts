import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import { Settings } from './settings';
import { SettingsData } from './settings-data';
import type { SettingEntry } from './settings-catalog';

const value = { number: null, flag: true, mode: null, languages: null };
const entry: SettingEntry = {
  key: 'Demo:Enabled', id: 'NEGATIVE_SCORE', group: 'Demo', kind: 'BOOLEAN', access: 'LIVE',
  consumer: 'API', minimum: null, maximum: null, unit: null, impact: 'NEW_EXAMS',
  source: 'ENVIRONMENT', inheritedSource: 'ENVIRONMENT', hasOverride: false, effective: value, inherited: value,
};
const hosts = { canEdit: true, drift: false, expected: 1, reporting: 1, workers: 1, appliedWorkers: 1,
    activeBatchSize: 10, activePollingIntervalSeconds: 5, pendingRestart: false };

function setup() {
  const snapshot = { revision: '0', requiredLanguage: 'en', hosts, entries: [entry, {
    ...entry, key: 'ScoreConfiguration:NegativeScore', group: 'Score',
  }] };
  const store = {
    data: signal<typeof snapshot | null>(snapshot), failed: signal(false), loading: signal(false),
    refresh: vi.fn(), accessKey: signal<string | null>('viewer'), canEdit: signal(false),
  };
  TestBed.configureTestingModule({ imports: [Settings], providers: [provideRouter([]), provideTranslateService()] });
  TestBed.overrideComponent(Settings, { set: { providers: [{ provide: SettingsData, useValue: store }] } });
  const fixture = TestBed.createComponent(Settings);
  fixture.detectChanges();
  return { fixture, root: fixture.nativeElement as HTMLElement, store, snapshot };
}

describe('Settings', () => {
  it('searches across categories, supports an extension and clears search when access is lost', () => {
    const { fixture, root, store } = setup();
    expect(root.querySelectorAll('nav button')).toHaveLength(2);
    expect(root.querySelector('section')?.textContent).toContain('ScoreConfiguration:NegativeScore');
    const input = root.querySelector<HTMLInputElement>('input[type=search]')!;
    input.value = 'Demo:Enabled';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(root.querySelector('section')?.textContent).toContain('Demo:Enabled');
    expect(root.querySelector('section')?.textContent).toContain('settingsCatalog.boolean.true');
    expect(root.querySelector('app-setting-field input')).toBeNull();
    store.accessKey.set('other');
    fixture.detectChanges();
    expect(input.value).toBe('');
    store.data.set(null);
    fixture.detectChanges();
    expect(root.querySelector('app-setting-field')).toBeNull();
  });

  it('shows incomplete rollout and offers a read-only refresh', () => {
    const { fixture, root, store, snapshot } = setup();
    store.data.set({ ...snapshot, hosts: { ...hosts, canEdit: false, pendingRestart: true, reporting: 0 } });
    fixture.detectChanges();
    expect(root.textContent).toContain('settings.unverified');
    expect(root.textContent).toContain('settings.restart');
    root.querySelector<HTMLButtonElement>('button')!.click();
    expect(store.refresh).toHaveBeenCalledOnce();
  });
});
