import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { PreviewApplicationSettingsMutation } from '../../../graphql/generated';
import type { FeatureState, SettingEntry } from './settings-catalog';
import { SettingsPreview } from './settings-preview';

type Review = PreviewApplicationSettingsMutation['previewApplicationSettings'];
const current = { number: 75, flag: null, mode: null, languages: null };
const proposed = { ...current, number: 80 };
const score: SettingEntry = {
  feature: null,
  key: 'ScoreConfiguration:PassingPercentage', group: 'Score', id: 'PASSING_PERCENTAGE',
  access: 'LIVE', kind: 'NUMBER', unit: 'percent', minimum: 0, maximum: 100,
  consumer: 'API', impact: 'NEW_EXAMS', source: 'SAVED', inheritedSource: 'FILE',
  hasOverride: true, effective: current, inherited: proposed,
};
const batch: SettingEntry = {
  ...score, key: 'BackgroundJobConfiguration:BatchSize', id: 'BATCH_SIZE', group: 'BackgroundJob',
  access: 'RESTART', unit: 'jobs', minimum: 1, consumer: 'WORKER', impact: 'RESTART',
};
const dispatch: FeatureState = {
  subgroup: 'Reporting', timing: 'DISPATCH', configured: true, available: true, requires: [], anyOf: [], blockedBy: [],
  existing: 'KEEP_COMMITMENTS', queue: 'REQUIRE_NEW_REPORT', queueId: 'FEATURE_DISPATCH_REPORTS',
};
const request: FeatureState = {
  ...dispatch, timing: 'ADMISSION', queue: 'KEEP_QUEUED', requires: ['FEATURE_DISPATCH_REPORTS'],
};
const on = { ...current, number: null, flag: true };
const off = { ...on, flag: false };
const dispatchRow: SettingEntry = {
  ...score, key: 'Features:DispatchReports', group: 'Features', id: 'FEATURE_DISPATCH_REPORTS',
  feature: dispatch, kind: 'BOOLEAN', effective: on, inherited: off, impact: 'FEATURE', consumer: 'BOTH',
};
const requestRow: SettingEntry = {
  ...dispatchRow, key: 'Features:RequestReports', id: 'FEATURE_REQUEST_REPORTS', feature: request, source: 'LOCKED',
};
const pause: Review['changes'][number] = {
  id: 'FEATURE_DISPATCH_REPORTS', operation: 'RESET', current: on, requested: null, projected: off,
  source: 'FILE', consumer: 'BOTH', impact: 'FEATURE', pinsInheritedValue: false,
};
const impacts: Review['featureChanges'] = [
  { id: pause.id, direct: true, before: dispatch, after: { ...dispatch, configured: false, available: false } },
  { id: 'FEATURE_REQUEST_REPORTS', direct: false, before: request,
    after: { ...request, available: false, blockedBy: [pause.id] } },
];
const changes: Review['changes'] = [
  {
    id: 'PASSING_PERCENTAGE', operation: 'RESET', current, requested: null, projected: proposed,
    source: 'FILE', consumer: 'API', impact: 'NEW_EXAMS', pinsInheritedValue: false,
  },
  {
    id: 'BATCH_SIZE', operation: 'SET', current, requested: proposed, projected: proposed,
    source: 'SAVED', consumer: 'WORKER', impact: 'RESTART', pinsInheritedValue: true,
  },
];

function setup(overrides: Partial<Review> = {}, entries = [score, batch], busy = false) {
  TestBed.configureTestingModule({ imports: [SettingsPreview], providers: [provideTranslateService()] });
  const fixture = TestBed.createComponent(SettingsPreview);
  const review: Review = {
    confirmation: 'synthetic-review', expiresAtUtc: new Date(Date.now() + 60_000).toISOString(),
    errorId: null, errorCode: null, changes, featureChanges: [], queues: null, ...overrides,
  };
  fixture.componentRef.setInput('review', review);
  fixture.componentRef.setInput('entries', entries);
  fixture.componentRef.setInput('busy', busy);
  const confirmed = vi.fn();
  const dismissed = vi.fn();
  fixture.componentInstance.confirmed.subscribe(confirmed);
  fixture.componentInstance.dismissed.subscribe(dismissed);
  fixture.detectChanges();
  const root = fixture.nativeElement as HTMLElement;
  const dialog = root.querySelector('dialog')!;
  const cancel = dialog.querySelector<HTMLButtonElement>('[data-action=cancel]')!;
  const confirm = dialog.querySelector<HTMLButtonElement>('[data-action=confirm]')!;
  return { fixture, dialog, cancel, confirm, confirmed, dismissed };
}

describe('SettingsPreview', () => {
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('shows that resetting templates keeps policies and does not change delivery', () => {
    const before: FeatureState = {
      ...dispatch, subgroup: 'Creation', timing: 'CREATION', existing: 'KEEP_POLICIES', queue: 'UNCHANGED',
      queueId: null, anyOf: ['FEATURE_CREATE_STANDALONE', 'FEATURE_CREATE_SESSIONS'],
    };
    const row: SettingEntry = {
      ...dispatchRow, id: 'FEATURE_TEMPLATES', key: 'Features:Templates', feature: before,
      source: 'SAVED', inheritedSource: 'CODE', consumer: 'API', hasOverride: true,
    };
    const { dialog, confirm } = setup({
      changes: [{ ...pause, id: 'FEATURE_TEMPLATES', source: 'CODE', consumer: 'API' }],
      featureChanges: [{
        id: 'FEATURE_TEMPLATES', direct: true, before, after: { ...before, configured: false, available: false },
      }],
    }, [row]);
    expect(dialog.textContent).toContain('settingsCatalog.label.Features_Templates');
    expect(dialog.textContent).toContain('settingsPreview.restored');
    expect(dialog.textContent).toContain('settingsFeatures.existing.KEEP_POLICIES');
    expect(dialog.textContent).not.toContain('settingsFeatures.freshReport');
    expect(confirm.disabled).toBe(false);
  });

  it('refuses to confirm a participant group review against an older or incomplete settings catalog', () => {
    const { fixture, dialog, confirm, confirmed } = setup();
    const before: FeatureState = {
      ...dispatch, subgroup: 'Creation', timing: 'STAFF_ACTION', queue: 'UNCHANGED', queueId: null,
    };
    const rows = [
      { ...dispatchRow, id: 'FEATURE_MANAGE_PARTICIPANT_GROUPS', key: 'Features:ManageParticipantGroups',
        consumer: 'API', feature: before },
      { ...dispatchRow, id: 'FEATURE_IMPORT_PARTICIPANT_GROUPS', key: 'Features:ImportParticipantGroups',
        consumer: 'API', feature: { ...before, timing: 'CREATION',
          anyOf: ['FEATURE_CREATE_STANDALONE', 'FEATURE_CREATE_SESSIONS'] } },
    ];
    fixture.componentRef.setInput('review', {
      ...fixture.componentInstance.review(),
      changes: rows.map(row => ({ ...pause, id: row.id, consumer: 'API', source: 'CODE' })),
      featureChanges: rows.map(row => ({
        id: row.id, direct: true, before: row.feature,
        after: { ...row.feature, configured: false, available: false },
      })),
    });
    for (const entries of [[score, batch], rows.slice(0, 1)]) {
      fixture.componentRef.setInput('entries', entries);
      fixture.detectChanges();
      expect(confirm.disabled).toBe(true);
      confirm.click();
      expect(confirmed).not.toHaveBeenCalled();
    }
    fixture.componentRef.setInput('entries', rows);
    fixture.detectChanges();
    expect(confirm.disabled).toBe(false);
    expect(dialog.textContent).toContain('settingsCatalog.label.Features_ManageParticipantGroups');
    expect(dialog.textContent).toContain('settingsCatalog.label.Features_ImportParticipantGroups');
    expect(dialog.textContent).not.toContain('settingsFeatures.freshReport');
  });

  it('distinguishes direct resets from indirect availability, including locked choices and a reissue warning', () => {
    const { fixture, dialog, confirm } = setup({ changes: [pause], featureChanges: impacts }, [dispatchRow, requestRow]);
    const groups = dialog.querySelectorAll('section');
    expect(groups).toHaveLength(2);
    expect(groups[0].textContent).toContain('settingsCatalog.impact.FEATURE');
    expect(groups[0].textContent).toContain('settingsPreview.restored');
    expect(groups[0].textContent).toContain('settingsFeatures.queue.REQUIRE_NEW_REPORT');
    expect(groups[1].textContent).toContain('settingsFeatures.indirect');
    expect(groups[1].textContent).toContain('settingsFeatures.blockedBy');
    expect(groups[1].textContent).toContain('settingsCatalog.label.Features_RequestReports');
    expect(groups[1].textContent).not.toContain('settingsPreview.restored');
    expect(dialog.querySelector('app-banner [role=alert]')?.textContent).toContain('settingsFeatures.freshReport');
    dialog.querySelector<HTMLButtonElement>('app-banner [role=alert] button')!.click();
    fixture.detectChanges();
    expect(dialog.querySelector('app-banner [role=alert]')).toBeNull();
    expect(confirm.disabled).toBe(false);
  });

  it.each([
    { reason: 'missing', effects: [] },
    { reason: 'duplicate', effects: [impacts[0], impacts[0]] },
    { reason: 'contradictory', effects: [{ ...impacts[0], after: dispatch }] },
    { reason: 'incorrectly indirect', effects: [{ ...impacts[0], direct: false }] },
  ])('does not confirm a $reason direct feature impact', ({ effects }) => {
    const { dialog, confirm } = setup({ changes: [pause], featureChanges: effects }, [dispatchRow]);
    expect(dialog.querySelector('article')).toBeNull();
    expect(confirm.disabled).toBe(true);
  });

  it('groups previous and proposed values by impact, including resets, pins and roles', () => {
    const { dialog } = setup();
    expect(dialog.getAttribute('aria-labelledby')).toBe(dialog.querySelector('h2')?.id);
    const sections = dialog.querySelectorAll('section');
    expect(sections).toHaveLength(2);
    expect(sections[0].textContent).toContain('settingsCatalog.impact.NEW_EXAMS');
    expect(sections[0].textContent).toContain('settingsCatalog.consumer.API');
    expect(sections[0].textContent).toContain('settingsPreview.restored');
    expect(sections[0].textContent).toContain('75');
    expect(sections[0].textContent).toContain('80');
    expect(sections[1].textContent).toContain('settingsPreview.pinned');
    expect(sections[1].textContent).toContain('settingsCatalog.consumer.WORKER');
    expect(sections[1].textContent).toContain('settings.restart');
    expect(dialog.innerHTML).not.toContain('synthetic-review');
  });

  it('emits dismissal on native Escape without applying the draft', () => {
    const { dialog, confirmed, dismissed } = setup();
    const event = new Event('cancel', { cancelable: true });
    dialog.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
    expect(dismissed).toHaveBeenCalledOnce();
    expect(confirmed).not.toHaveBeenCalled();
  });

  it('blocks repeated activation and dismissal before the parent updates busy', () => {
    const { confirm, cancel, confirmed, dismissed } = setup();
    confirm.click();
    confirm.click();
    cancel.click();
    expect(confirmed).toHaveBeenCalledOnce();
    expect(dismissed).not.toHaveBeenCalled();
  });

  it('disables both buttons and blocks native dismissal while saving', () => {
    const { dialog, confirm, cancel, dismissed } = setup({}, [score, batch], true);
    expect(confirm.disabled && cancel.disabled).toBe(true);
    dialog.dispatchEvent(new Event('cancel', { cancelable: true }));
    expect(dismissed).not.toHaveBeenCalled();
  });

  it('announces expiry and leaves cancellation available', () => {
    vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout'] });
    const { dialog, confirm, fixture, cancel, dismissed } = setup();
    // Angular's stability scheduler can itself be waiting on the frozen timer.
    // Render each side of the expiry boundary without waiting for wall-clock time.
    vi.advanceTimersByTime(59_999);
    fixture.detectChanges();
    expect(confirm.disabled).toBe(false);
    expect(dialog.querySelector('[role=alert]')).toBeNull();
    vi.advanceTimersByTime(1);
    fixture.detectChanges();
    expect(dialog.querySelector('[role=alert]')?.textContent).toContain('settingsPreview.expired');
    expect(confirm.disabled).toBe(true);
    cancel.click();
    expect(dismissed).toHaveBeenCalledOnce();
  });

  it('rechecks the deadline on confirm even if a background tab delayed the expiry timer', () => {
    const { confirm, confirmed } = setup();
    vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 61_000);
    confirm.click();
    expect(confirmed).not.toHaveBeenCalled();
  });

  it.each([
    { reason: 'missing', entries: [score] },
    { reason: 'locked', entries: [score, { ...batch, source: 'LOCKED' as const }] },
    { reason: 'protected', entries: [score, { ...batch, access: 'SECRET' as const }] },
  ])('rejects a batch with a $reason entry', ({ entries }) => {
    const { dialog, confirm } = setup({}, entries);
    expect(dialog.querySelector('article')).toBeNull();
    expect(confirm.disabled).toBe(true);
  });
});
