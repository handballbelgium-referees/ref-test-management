import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { firstValueFrom, of } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { GetApplicationSettingsGQL, PreviewApplicationSettingsGQL, ApplyApplicationSettingsGQL } from '../../../graphql/generated';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { Permissions } from '../auth/models/permissions';
import { Settings } from './settings';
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

describe('Settings workflow', () => {
  it('lets a viewer find localized fields, then clears the page immediately on revocation', async () => {
    const grants = signal<string[]>([Permissions.Settings.View]);
    const fetch = vi.fn(() => of({ data: { applicationSettings: {
      entries: [entry], revision: '0', requiredLanguage: 'en', hosts,
    } } }));
    TestBed.configureTestingModule({
      imports: [Settings],
      providers: [
        provideRouter([]), provideTranslateService(),
        { provide: Auth, useValue: { isAuthenticated: signal(true), user: signal({ sub: 'viewer' }) } },
        { provide: PermissionsService, useValue: {
          permissions: grants, hasPermission: (key: string) => grants().includes(key),
        } },
        { provide: GetApplicationSettingsGQL, useValue: { fetch } },
        { provide: PreviewApplicationSettingsGQL, useValue: { mutate: vi.fn() } },
        { provide: ApplyApplicationSettingsGQL, useValue: { mutate: vi.fn() } },
      ],
    });
    const translation = TestBed.inject(TranslateService);
    translation.setTranslation('fr', { settingsCatalog: { label: { Demo_Enabled: 'Activé' } } });
    await firstValueFrom(translation.use('fr'));
    const fixture = TestBed.createComponent(Settings);
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    const search = root.querySelector<HTMLInputElement>('input[type=search]')!;
    search.value = 'active';
    search.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(root.textContent).toContain('Activé');
    expect(root.querySelector('app-setting-field input')).toBeNull();
    grants.set([]);
    fixture.detectChanges();
    expect(root.querySelector('app-setting-field')).toBeNull();
    expect(root.querySelector('[role=alert]')?.textContent).toContain('settings.failed');
    expect(fetch).toHaveBeenCalledOnce();
  });

  it.each(['SET', 'RESET', 'PARTIAL', 'NO_CHANGE', 'EXPIRED'] as const)('checks the complete test-only toggle review via %s', async scenario => {
    const operation = scenario === 'RESET' ? 'RESET' : 'SET';
    const saved = operation === 'RESET';
    const initial = { ...entry, hasOverride: saved, source: saved ? 'SAVED' : 'ENVIRONMENT',
      effective: { ...value, flag: !saved } };
    const final = { ...entry, hasOverride: !saved, effective: { ...value, flag: saved } };
    const change = { id: 'NEGATIVE_SCORE', operation, ...(saved ? {} : { flag: false }) };
    const selection = { revision: '0', changes: [change] };
    const fetch = vi.fn().mockReturnValueOnce(of({ data: { applicationSettings: {
      entries: [initial], revision: '0', requiredLanguage: 'en', hosts,
    } } })).mockReturnValue(of({ data: { applicationSettings: {
      entries: [final], revision: '1', requiredLanguage: 'en', hosts,
    } } }));
    const preview = vi.fn(() => of({ data: { previewApplicationSettings: {
      confirmation: 'local-review', expiresAtUtc: new Date(Date.now() + 300000).toISOString(),
      featureChanges: [], queues: null,
      errorCode: scenario === 'NO_CHANGE' || scenario === 'EXPIRED' ? scenario : null,
      changes: scenario === 'PARTIAL' ? [] : [{ ...change, current: initial.effective, projected: final.effective, source: final.source,
        impact: entry.impact, consumer: entry.consumer, pinsInheritedValue: false }],
    } } }));
    const apply = vi.fn(() => of({ data: { applyApplicationSettings: { revision: '1', errorCode: null } } }));
    TestBed.configureTestingModule({
      imports: [Settings],
      providers: [
        provideRouter([]), provideTranslateService(),
        { provide: Auth, useValue: { isAuthenticated: signal(true), user: signal({ sub: 'editor' }) } },
        { provide: PermissionsService, useValue: {
          permissions: signal([Permissions.Settings.View, Permissions.Settings.Edit]), hasPermission: () => true,
        } },
        { provide: GetApplicationSettingsGQL, useValue: { fetch } },
        { provide: PreviewApplicationSettingsGQL, useValue: { mutate: preview } },
        { provide: ApplyApplicationSettingsGQL, useValue: { mutate: apply } },
      ],
    });
    const fixture = TestBed.createComponent(Settings);
    const root = fixture.nativeElement as HTMLElement;
    async function settle() {
      // The service and page each await the command before Angular schedules rendering.
      await new Promise(resolve => setTimeout(resolve, 0));
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    }
    const button = (action: string) => root.querySelector<HTMLButtonElement>('[data-action=' + action + ']')!;
    await settle();
    expect(button('review')).toBeNull();
    root.querySelector('summary')!.click();
    if (saved) button('restore').click();
    else root.querySelector<HTMLInputElement>('input[type=checkbox]')!.click();
    await settle();
    const search = root.querySelector<HTMLInputElement>('input[type=search]')!;
    search.value = 'unrelated';
    search.dispatchEvent(new Event('input'));
    await settle();
    expect(root.querySelector('app-setting-field')).toBeNull();
    button('review').click();
    button('review').click();
    await settle();
    expect(preview).toHaveBeenCalledOnce();
    expect(preview).toHaveBeenCalledWith(expect.objectContaining({ variables: { input: selection } }));
    const notice = () => root.querySelector<HTMLElement>('app-banner [role=alert]');
    if (scenario === 'NO_CHANGE' || scenario === 'EXPIRED' || scenario === 'PARTIAL') {
      expect(button('confirm')).toBeNull();
      expect(apply).not.toHaveBeenCalled();
      const [key, color] = {
        PARTIAL: ['settingsEdit.failed', 'bg-red-50'],
        NO_CHANGE: ['settingsEdit.noChange', 'bg-blue-50'],
        EXPIRED: ['settingsPreview.expired', 'bg-yellow-50'],
      }[scenario];
      expect(notice()?.textContent).toContain(key);
      expect(notice()?.classList.contains(color)).toBe(true);
      expect(notice()?.querySelector('svg')).toBeTruthy();
      return;
    }
    button('cancel').click();
    await settle();
    expect(apply).not.toHaveBeenCalled();
    button('review').click();
    await settle();
    button('confirm').click();
    button('confirm').click();
    await settle();
    expect(apply).toHaveBeenCalledOnce();
    expect(apply).toHaveBeenCalledWith(expect.objectContaining({
      variables: { input: { ...selection, confirmation: 'local-review' } },
    }));
    expect(fetch).toHaveBeenCalledTimes(2);
    expect(notice()?.textContent).toContain('settingsEdit.saved');
    expect(notice()?.classList.contains('bg-success-50')).toBe(true);
    expect(notice()?.getAttribute('aria-live')).toBe('polite');
    notice()!.querySelector('button')!.click();
    await settle();
    expect(notice()).toBeNull();
    expect(button('review')).toBeNull();
  });
});
