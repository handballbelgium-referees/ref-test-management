import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { firstValueFrom, of, Subject } from 'rxjs';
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

const libraryIds = {
  Templates: 'FEATURE_TEMPLATES',
  ManageParticipantGroups: 'FEATURE_MANAGE_PARTICIPANT_GROUPS',
  ImportParticipantGroups: 'FEATURE_IMPORT_PARTICIPANT_GROUPS',
} as const satisfies Record<string, SettingEntry['id']>;

function libraryRow(name: keyof typeof libraryIds, source: 'SAVED' | 'CODE' | 'LOCKED'): SettingEntry {
  const active = source === 'SAVED';
  const management = name === 'ManageParticipantGroups';
  return {
    ...entry, key: 'Features:' + name, id: libraryIds[name], group: 'Features', impact: 'FEATURE',
    source, inheritedSource: 'CODE', hasOverride: active, effective: { ...value, flag: active },
    inherited: { ...value, flag: false }, feature: {
      subgroup: 'Creation', configured: active, available: active, requires: [], blockedBy: [],
      anyOf: management ? [] : ['FEATURE_CREATE_STANDALONE', 'FEATURE_CREATE_SESSIONS'],
      timing: management ? 'STAFF_ACTION' : 'CREATION',
      existing: name === 'Templates' ? 'KEEP_POLICIES' : 'KEEP_COMMITMENTS',
      queue: 'UNCHANGED', queueId: null,
    },
  };
}

describe('Settings workflow', () => {
  it.each(['same session', 'edit revoked', 'logout during Apply', 'interrupted Apply'])(
    'binds an impact preview to its verified settings owner for %s', async scenario => {
      const grants = signal<string[]>([Permissions.Settings.View, Permissions.Settings.Edit]);
      const suspension = new Subject<void>();
      const ready = new Subject<void>();
      const retirement = new Subject<void>();
      const on = (event: Subject<void>) => (callback: () => void) => {
        const handle = event.subscribe(callback);
        return () => handle.unsubscribe();
      };
      let owner = new AbortController();
      const session = {
        get lifetime() { return owner.signal; },
        locked: () => owner.signal.aborted,
        onSuspend: on(suspension), onReady: on(ready), onRetire: on(retirement),
      };
      const initial = libraryRow('Templates', 'CODE');
      const saved = libraryRow('Templates', 'SAVED');
      let committed = false;
      const fetch = vi.fn(() => of({ data: { applicationSettings: {
        entries: [committed ? saved : initial], revision: committed ? '1' : '0', requiredLanguage: 'en', hosts,
      } } }));
      const preview = vi.fn(() => of({ data: { previewApplicationSettings: {
        confirmation: 'local-review', expiresAtUtc: new Date(Date.now() + 300000).toISOString(),
        featureChanges: [{ id: initial.id, direct: true, before: initial.feature, after: saved.feature }],
        queues: null, errorCode: null, changes: [{
          id: initial.id, operation: 'SET', current: initial.effective, projected: saved.effective,
          source: saved.source, impact: initial.impact, consumer: initial.consumer, pinsInheritedValue: false,
        }],
      } } }));
      const reply = new Subject<unknown>();
      const apply = vi.fn(() => reply);
      TestBed.configureTestingModule({
        imports: [Settings],
        providers: [
          provideRouter([]), provideTranslateService(),
          { provide: Auth, useValue: { isAuthenticated: signal(true), user: signal({ sub: 'editor' }), session } },
          { provide: PermissionsService, useValue: {
            permissions: grants, hasPermission: (key: string) => grants().includes(key),
          } },
          { provide: GetApplicationSettingsGQL, useValue: { fetch } },
          { provide: PreviewApplicationSettingsGQL, useValue: { mutate: preview } },
          { provide: ApplyApplicationSettingsGQL, useValue: { mutate: apply } },
        ],
      });
      const fixture = TestBed.createComponent(Settings);
      const root: HTMLElement = fixture.nativeElement;
      const button = (action: string) => root.querySelector<HTMLButtonElement>('[data-action=' + action + ']')!;
      async function settle() {
        fixture.detectChanges();
        await fixture.whenStable();
        fixture.detectChanges();
      }
      await settle();
      root.querySelector('summary')!.click();
      root.querySelector<HTMLInputElement>('input[type=checkbox]')!.click();
      await settle();
      button('review').click();
      await new Promise(resolve => setTimeout(resolve, 0));
      await settle();
      const dialog = root.querySelector('dialog');
      expect(dialog?.querySelector('app-feature-impact')).toBeTruthy();
      const writing = scenario.endsWith('Apply');
      if (writing) {
        button('confirm').click();
        expect(reply.observed).toBe(true);
        committed = true;
      }

      suspension.next();
      owner.abort();
      if (scenario === 'logout during Apply') retirement.next();
      if (scenario === 'edit revoked') grants.set([Permissions.Settings.View]);
      await settle();
      expect(fetch).toHaveBeenCalledOnce();
      expect(reply.observed).toBe(false);
      reply.next({ data: { applyApplicationSettings: { revision: '1', errorCode: null } } });
      owner = new AbortController();
      ready.next();
      await settle();
      grants.set([Permissions.Settings.View, Permissions.Settings.Edit, Permissions.RefTests.ViewTitles]);
      await settle();
      if (scenario === 'same session') {
        expect(root.querySelector('dialog')).toBe(dialog);
        expect(button('confirm').disabled).toBe(false);
        expect(fetch).toHaveBeenCalledOnce();
      } else {
        expect(root.querySelector('dialog')).toBeNull();
        expect(button('review')).toBeNull();
        expect(root.textContent).not.toContain('settingsEdit.saved');
        if (scenario === 'interrupted Apply') {
          expect(fetch).toHaveBeenCalledTimes(2);
          expect(root.textContent).toContain('settingsEdit.matched');
        }
        if (scenario === 'logout during Apply') {
          expect(fetch).toHaveBeenCalledOnce();
          expect(root.querySelector('app-setting-field')).toBeNull();
        }
        if (scenario === 'edit revoked') expect(root.querySelector('app-setting-field')).toBeTruthy();
      }
      expect(preview).toHaveBeenCalledOnce();
      expect(apply).toHaveBeenCalledTimes(writing ? 1 : 0);
    },
  );

  it.each(['CODE', 'SAVED', 'LOCKED', 'MIXED_HOSTS'] as const)('shows library provenance and editability for %s', async scenario => {
    const mixed = scenario === 'MIXED_HOSTS';
    const source = mixed ? 'CODE' : scenario;
    const rows = [
      libraryRow('Templates', source),
      libraryRow('ManageParticipantGroups', source),
      libraryRow('ImportParticipantGroups', source),
    ];
    const fetch = vi.fn(() => of({ data: { applicationSettings: {
      entries: rows, revision: '1', requiredLanguage: 'en', hosts: { ...hosts, canEdit: !mixed, drift: mixed },
    } } }));
    TestBed.configureTestingModule({
      imports: [Settings],
      providers: [
        provideRouter([]), provideTranslateService(),
        { provide: Auth, useValue: { isAuthenticated: signal(true), user: signal({ sub: 'editor' }) } },
        { provide: PermissionsService, useValue: {
          permissions: signal([Permissions.Settings.View, Permissions.Settings.Edit]), hasPermission: () => true,
        } },
        { provide: GetApplicationSettingsGQL, useValue: { fetch } },
        { provide: PreviewApplicationSettingsGQL, useValue: { mutate: vi.fn() } },
        { provide: ApplyApplicationSettingsGQL, useValue: { mutate: vi.fn() } },
      ],
    });
    const fixture = TestBed.createComponent(Settings);
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    const search = root.querySelector<HTMLInputElement>('input[type=search]')!;
    if (mixed) expect(root.textContent).toContain('settings.drift');
    for (const row of rows) {
      search.value = row.key;
      search.dispatchEvent(new Event('input'));
      fixture.detectChanges();
      const field = root.querySelector<HTMLElement>('app-setting-field')!;
      expect(field.textContent).toContain('settingsCatalog.source.' + source);
      expect(field.textContent).toContain('settingsCatalog.label.' + row.key.replace(':', '_'));
      const checkbox = field.querySelector<HTMLInputElement>('input[type=checkbox]');
      if (source === 'LOCKED' || mixed) expect(checkbox).toBeNull();
      else expect(checkbox?.checked).toBe(source === 'SAVED');
    }
  });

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

  it.each([
    'SET', 'RESET', 'PARTIAL', 'NO_CHANGE', 'EXPIRED', 'ENABLE_TEMPLATES', 'RESET_TEMPLATES',
    'ENABLE_MANAGE', 'RESET_MANAGE', 'ENABLE_IMPORT', 'RESET_IMPORT',
  ] as const)(
    'reviews the actual setting selection before saving via %s', async scenario => {
    const library = scenario.endsWith('_TEMPLATES') ? 'Templates'
      : scenario.endsWith('_MANAGE') ? 'ManageParticipantGroups'
      : scenario.endsWith('_IMPORT') ? 'ImportParticipantGroups' : null;
    const operation = scenario.startsWith('RESET') ? 'RESET' : 'SET';
    const saved = operation === 'RESET';
    const initial = library ? libraryRow(library, saved ? 'SAVED' : 'CODE') : { ...entry, hasOverride: saved, source: saved ? 'SAVED' : 'ENVIRONMENT',
      effective: { ...value, flag: !saved } };
    const final = library ? libraryRow(library, saved ? 'CODE' : 'SAVED') : { ...entry, hasOverride: !saved, effective: { ...value, flag: saved } };
    const change = { id: initial.id, operation, ...(saved ? {} : { flag: !!library }) };
    const selection = { revision: '0', changes: [change] };
    const fetch = vi.fn().mockReturnValueOnce(of({ data: { applicationSettings: {
      entries: [initial], revision: '0', requiredLanguage: 'en', hosts,
    } } })).mockReturnValue(of({ data: { applicationSettings: {
      entries: [final], revision: '1', requiredLanguage: 'en', hosts,
    } } }));
    const preview = vi.fn(() => of({ data: { previewApplicationSettings: {
      confirmation: 'local-review', expiresAtUtc: new Date(Date.now() + 300000).toISOString(),
      featureChanges: library ? [{ id: initial.id, direct: true, before: initial.feature, after: final.feature }] : [], queues: null,
      errorCode: scenario === 'NO_CHANGE' || scenario === 'EXPIRED' ? scenario : null,
      changes: scenario === 'PARTIAL' ? [] : [{ ...change, current: initial.effective, projected: final.effective, source: final.source,
        impact: initial.impact, consumer: initial.consumer, pinsInheritedValue: false }],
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
    if (library) {
      const existing = library === 'Templates' ? 'KEEP_POLICIES' : 'KEEP_COMMITMENTS';
      expect(root.querySelector('dialog app-feature-impact')?.textContent).toContain('settingsFeatures.existing.' + existing);
      expect(root.querySelector('dialog')?.textContent).toContain('settingsCatalog.label.Features_' + library);
      expect(root.querySelector('dialog')?.textContent).not.toContain('settingsFeatures.freshReport');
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
