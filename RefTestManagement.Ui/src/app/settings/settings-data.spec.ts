import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Subject } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import {
  ApplyApplicationSettingsGQL, ApplyApplicationSettingsInput, ApplyApplicationSettingsMutation,
  GetApplicationSettingsGQL, GetApplicationSettingsQuery,
  PreviewApplicationSettingsGQL, PreviewApplicationSettingsInput, PreviewApplicationSettingsMutation,
} from '../../../graphql/generated';
import { Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { SettingsData } from './settings-data';

const { View, Edit } = Permissions.Settings;
type Result<T = GetApplicationSettingsQuery> = { data?: T; error?: Error; loading?: boolean };

const draft: PreviewApplicationSettingsInput = {
  revision: '1',
  changes: [
    { id: 'BATCH_SIZE', operation: 'RESET' },
    { id: 'SCHEDULED_DELAY_MINUTES', operation: 'SET', number: 0 },
  ],
};
const save: ApplyApplicationSettingsInput = { ...draft, confirmation: 'test-confirmation' };
const reviewed: PreviewApplicationSettingsMutation = {
  previewApplicationSettings: {
    confirmation: save.confirmation, expiresAtUtc: '2031-02-01T10:00:00Z', changes: [],
    featureChanges: [], queues: null,
    errorCode: null, errorId: null,
  },
};
const applied: ApplyApplicationSettingsMutation = {
  applyApplicationSettings: { revision: '2', errorCode: null, errorId: null },
};

function response(revision: string, canEdit = true): GetApplicationSettingsQuery {
  return {
    applicationSettings: {
      revision, requiredLanguage: 'en', entries: [], queues: null,
      hosts: {
        canEdit, drift: false, expected: 1, reporting: 1, workers: 1, appliedWorkers: 1,
        activeBatchSize: 10, activePollingIntervalSeconds: 5, pendingRestart: false,
      },
    },
  };
}

function setup(grants: string[] = [View, Edit], session?: object) {
  const permissions = signal(grants);
  const isAuthenticated = signal(true);
  const user = signal<{ sub: string } | null>({ sub: 'first' });
  const requests: Subject<Result>[] = [];
  const preview = new Subject<Result<PreviewApplicationSettingsMutation>>();
  const apply = new Subject<Result<ApplyApplicationSettingsMutation>>();
  const sendPreview = vi.fn(() => preview);
  const sendApply = vi.fn(() => apply);
  const fetch = vi.fn(() => {
    const request = new Subject<Result>();
    requests.push(request);
    return request;
  });
  TestBed.configureTestingModule({
    providers: [
      SettingsData,
      { provide: Auth, useValue: { isAuthenticated, user, session } },
      { provide: PermissionsService, useValue: {
        permissions, hasPermission: (key: string) => permissions().includes(key),
      } },
      { provide: GetApplicationSettingsGQL, useValue: { fetch } },
      { provide: PreviewApplicationSettingsGQL, useValue: { mutate: sendPreview } },
      { provide: ApplyApplicationSettingsGQL, useValue: { mutate: sendApply } },
    ],
  });
  const service = TestBed.inject(SettingsData);
  TestBed.tick();
  return { service, permissions, isAuthenticated, user, requests, fetch, preview, apply, sendPreview, sendApply };
}

describe('SettingsData', () => {
  it('resumes an unfinished read once and discards a pending preview without replay', async () => {
    let owner = new AbortController();
    const suspension = new Subject<void>();
    const ready = new Subject<void>();
    const on = (event: Subject<void>) => (callback: () => void) => {
      const next = event.subscribe(callback);
      return () => next.unsubscribe();
    };
    const session = {
      get lifetime() { return owner.signal; },
      locked: () => owner.signal.aborted,
      onSuspend: on(suspension), onReady: on(ready), onRetire: on(new Subject<void>()),
    };
    const { service, requests, preview, sendPreview, sendApply } = setup([View, Edit], session);
    suspension.next();
    owner.abort();
    expect(requests[0].observed).toBe(false);
    requests[0].next({ data: response('old') });
    expect(service.data()).toBeNull();
    expect(service.failed()).toBe(false);
    owner = new AbortController();
    ready.next();
    TestBed.tick();
    requests[1].next({ data: response('1') });
    const pending = service.preview(draft);
    expect(preview.observed).toBe(true);
    suspension.next();
    owner.abort();
    expect(preview.observed).toBe(false);
    preview.next({ data: reviewed });
    expect(await pending).toBeNull();
    expect(await service.apply(save)).toBeNull();
    owner = new AbortController();
    ready.next();
    TestBed.tick();
    expect(service.data()?.revision).toBe('1');
    expect(requests).toHaveLength(2);
    expect(sendPreview).toHaveBeenCalledOnce();
    expect(sendApply).not.toHaveBeenCalled();
  });

  it('never edits an incomplete feature projection but permits an unavailable queue estimate', () => {
    const { service, requests } = setup();
    const snapshot = response('1');
    snapshot.applicationSettings.entries.push({
      key: 'Features:CreateSessions', group: 'Features', id: 'FEATURE_CREATE_SESSIONS',
      kind: 'BOOLEAN', access: 'LIVE', impact: 'FEATURE', consumer: 'BOTH',
      minimum: null, maximum: null, unit: null, inherited: null, effective: null,
      source: 'CODE', inheritedSource: 'CODE', hasOverride: false, feature: null,
    });
    requests[0].next({ data: snapshot });
    expect(service.failed()).toBe(true);
    expect(service.canEdit()).toBe(false);
    service.refresh();
    TestBed.tick();
    requests[1].next({ data: response('2') });
    expect(service.data()?.queues).toBeNull();
    expect(service.canEdit()).toBe(true);
  });

  it('requires an authenticated identity and the view grant before reading', () => {
    const { service, permissions, user, fetch, requests } = setup([Edit]);
    service.refresh();
    TestBed.tick();
    expect(fetch).not.toHaveBeenCalled();
    expect(service.accessKey()).toBeNull();
    expect(service.loading()).toBe(false);
    user.set(null);
    permissions.set([View]);
    TestBed.tick();
    expect(fetch).not.toHaveBeenCalled();
    user.set({ sub: 'viewer' });
    TestBed.tick();
    expect(fetch).toHaveBeenCalledExactlyOnceWith({
      fetchPolicy: 'no-cache', errorPolicy: 'none', context: { queryDeduplication: false },
    });
    expect(service.loading()).toBe(true);
    requests[0].next({ data: response('1') });
    expect(service.data()?.revision).toBe('1');
    expect(service.loading()).toBe(false);
    expect(service.canEdit()).toBe(false);
  });

  it('checks host coverage and clears editor data when grants change, even before the next tick', () => {
    const { service, permissions, requests } = setup();
    requests[0].next({ data: response('1', false) });
    expect(service.canEdit()).toBe(false);
    service.refresh();
    expect(service.data()).toBeNull();
    TestBed.tick();
    requests[1].next({ data: response('2') });
    expect(service.canEdit()).toBe(true);
    permissions.set([Edit, View]);
    TestBed.tick();
    expect(requests).toHaveLength(2);
    expect(service.data()?.revision).toBe('2');
    const owner = service.accessKey();
    permissions.set([Edit, View, Permissions.RefTests.ViewTitles]);
    TestBed.tick();
    expect(service.accessKey()).toBe(owner);
    expect(requests).toHaveLength(2);
    permissions.set([View]);
    expect(service.canEdit()).toBe(false);
    expect(service.data()).toBeNull();
    TestBed.tick();
    requests[2].next({ data: response('3') });
    expect(service.data()?.revision).toBe('3');
    expect(service.canEdit()).toBe(false);
    permissions.set([]);
    expect(service.data()).toBeNull();
    TestBed.tick();
    expect(requests[2].observed).toBe(false);
    expect(requests).toHaveLength(3);
  });

  it('ignores a previous identity’s response before cancellation and erases state on logout', () => {
    const { service, user, isAuthenticated, requests } = setup();
    const key = service.accessKey();
    user.set({ sub: 'second' });
    requests[0].next({ data: response('1') });
    expect(service.accessKey()).not.toBe(key);
    expect(service.data()).toBeNull();
    TestBed.tick();
    expect(requests[0].observed).toBe(false);
    requests[1].next({ data: response('2') });
    expect(service.data()?.revision).toBe('2');
    isAuthenticated.set(false);
    expect(service.data()).toBeNull();
    expect(service.canEdit()).toBe(false);
    TestBed.tick();
    expect(requests[1].observed).toBe(false);
    expect(service.failed()).toBe(false);
    expect(service.loading()).toBe(false);
    expect(requests).toHaveLength(2);
  });

  it('cancels a superseded request and ignores its late error', () => {
    const { service, requests } = setup();
    service.refresh();
    TestBed.tick();
    expect(requests[0].observed).toBe(false);
    requests[1].next({ data: response('2') });
    requests[0].error(new Error('discarded'));
    expect(service.failed()).toBe(false);
    expect(service.data()?.revision).toBe('2');
  });

  it('drops partial results and error bodies and only retries on explicit refresh', () => {
    const { service, requests, fetch } = setup();
    requests[0].next({ error: new Error('test-marker'), data: response('1') });
    expect(service.data()).toBeNull();
    expect(service.failed()).toBe(true);
    expect(service.canEdit()).toBe(false);
    TestBed.tick();
    expect(fetch).toHaveBeenCalledTimes(1);
    service.refresh();
    TestBed.tick();
    requests[1].error(new Error('test-marker'));
    expect(service.failed()).toBe(true);
    expect(service.loading()).toBe(false);
    expect(service.data()).toBeNull();
    service.refresh();
    expect(service.failed()).toBe(false);
    TestBed.tick();
    requests[2].next({ data: response('3') });
    expect(service.data()?.revision).toBe('3');
    expect(service.failed()).toBe(false);
  });

  it('sends reviewed changes once, skips loading emissions and leaves refresh to the page', async () => {
    const { service, requests, preview, apply, sendPreview, sendApply } = setup();
    requests[0].next({ data: response('1') });
    const options = { fetchPolicy: 'no-cache', errorPolicy: 'none', context: { queryDeduplication: false } };
    const reviewing = service.preview(draft);
    expect(sendPreview).toHaveBeenCalledExactlyOnceWith({ ...options, variables: { input: draft } });
    preview.next({ loading: true });
    expect(preview.observed).toBe(true);
    preview.next({ loading: false, data: reviewed });
    expect(await reviewing).toEqual(reviewed.previewApplicationSettings);
    const saving = service.apply(save);
    expect(sendApply).toHaveBeenCalledExactlyOnceWith({ ...options, variables: { input: save } });
    apply.next({ loading: true });
    expect(apply.observed).toBe(true);
    apply.next({ loading: false, data: applied });
    expect(await saving).toEqual(applied.applyApplicationSettings);
    TestBed.tick();
    expect(requests).toHaveLength(1);
    expect(service.data()?.revision).toBe('1');
  });

  it('blocks both commands without edit access, verified coverage or the loaded revision', async () => {
    const { service, permissions, requests, sendPreview, sendApply } = setup([View]);
    async function blocked() {
      expect(await service.preview(draft)).toBeNull();
      expect(await service.apply(save)).toBeNull();
    }
    requests[0].next({ data: response('1') });
    await blocked();
    permissions.set([View, Edit]);
    TestBed.tick();
    await blocked();
    requests[1].next({ data: response('1', false) });
    await blocked();
    service.refresh();
    TestBed.tick();
    requests[2].next({ data: response('2') });
    await blocked();
    expect(sendPreview).not.toHaveBeenCalled();
    expect(sendApply).not.toHaveBeenCalled();
  });

  it('returns typed server rejections while discarding transport errors and partial data', async () => {
    const { service, requests, preview, apply, sendApply } = setup();
    requests[0].next({ data: response('1') });
    const rejection = { ...reviewed.previewApplicationSettings, confirmation: null, errorCode: 'STALE' };
    const reviewing = service.preview(draft);
    preview.next({ data: { previewApplicationSettings: rejection } });
    expect(await reviewing).toEqual(rejection);
    const partial = service.preview(draft);
    preview.next({ data: reviewed, error: new Error('test-marker') });
    expect(await partial).toBeNull();
    const saving = service.apply(save);
    apply.error(new Error('test-marker'));
    expect(await saving).toBeNull();
    TestBed.tick();
    expect(sendApply).toHaveBeenCalledTimes(1);
    expect(requests).toHaveLength(1);
  });

  it('discards a late confirmation from a different identity before the next change detection', async () => {
    const { service, requests, user, preview } = setup();
    requests[0].next({ data: response('1') });
    const pending = service.preview(draft);
    user.set({ sub: 'second' });
    preview.next({ data: reviewed });
    expect(await pending).toBeNull();
    expect(service.data()).toBeNull();
  });

  it('cancels pending commands on refresh and role loss without accepting later results', async () => {
    const { service, permissions, requests, preview, apply } = setup();
    requests[0].next({ data: response('1') });
    const reviewing = service.preview(draft);
    service.refresh();
    TestBed.tick();
    expect(preview.observed).toBe(false);
    expect(await reviewing).toBeNull();
    requests[1].next({ data: response('1') });
    const saving = service.apply(save);
    expect(apply.observed).toBe(true);
    permissions.set([View]);
    TestBed.tick();
    expect(apply.observed).toBe(false);
    apply.next({ data: applied });
    expect(await saving).toBeNull();
  });

  it('detaches an unfinished apply when the page provider is destroyed', async () => {
    const { service, requests, apply } = setup();
    requests[0].next({ data: response('1') });
    const pending = service.apply(save);
    expect(apply.observed).toBe(true);
    TestBed.resetTestingModule();
    expect(apply.observed).toBe(false);
    expect(await pending).toBeNull();
  });
});
