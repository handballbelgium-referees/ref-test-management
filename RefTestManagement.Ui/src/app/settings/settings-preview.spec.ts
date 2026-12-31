import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { PreviewApplicationSettingsMutation } from '../../../graphql/generated';
import type { SettingEntry } from './settings-catalog';
import { SettingsPreview } from './settings-preview';

type Review = PreviewApplicationSettingsMutation['previewApplicationSettings'];
const current = { number: 75, flag: null, mode: null, languages: null };
const proposed = { ...current, number: 80 };
const score: SettingEntry = {
  key: 'ScoreConfiguration:PassingPercentage', group: 'Score', id: 'PASSING_PERCENTAGE',
  access: 'LIVE', kind: 'NUMBER', unit: 'percent', minimum: 0, maximum: 100,
  consumer: 'API', impact: 'NEW_EXAMS', source: 'SAVED', inheritedSource: 'FILE',
  hasOverride: true, effective: current, inherited: proposed,
};
const batch: SettingEntry = {
  ...score, key: 'BackgroundJobConfiguration:BatchSize', id: 'BATCH_SIZE', group: 'BackgroundJob',
  access: 'RESTART', unit: 'jobs', minimum: 1, consumer: 'WORKER', impact: 'RESTART',
};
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

async function setup(overrides: Partial<Review> = {}, entries = [score, batch], busy = false) {
  TestBed.configureTestingModule({ imports: [SettingsPreview], providers: [provideTranslateService()] });
  const fixture = TestBed.createComponent(SettingsPreview);
  const review: Review = {
    confirmation: 'synthetic-review', expiresAtUtc: new Date(Date.now() + 60_000).toISOString(),
    errorId: null, errorCode: null, changes, ...overrides,
  };
  fixture.componentRef.setInput('review', review);
  fixture.componentRef.setInput('entries', entries);
  fixture.componentRef.setInput('busy', busy);
  const confirmed = vi.fn();
  const dismissed = vi.fn();
  fixture.componentInstance.confirmed.subscribe(confirmed);
  fixture.componentInstance.dismissed.subscribe(dismissed);
  await fixture.whenStable();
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

  it('groups previous and proposed values by impact, including resets, pins and roles', async () => {
    const { dialog } = await setup();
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

  it('emits dismissal on native Escape without applying the draft', async () => {
    const { dialog, confirmed, dismissed } = await setup();
    const event = new Event('cancel', { cancelable: true });
    dialog.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
    expect(dismissed).toHaveBeenCalledOnce();
    expect(confirmed).not.toHaveBeenCalled();
  });

  it('blocks repeated activation and dismissal before the parent updates busy', async () => {
    const { confirm, cancel, confirmed, dismissed } = await setup();
    confirm.click();
    confirm.click();
    cancel.click();
    expect(confirmed).toHaveBeenCalledOnce();
    expect(dismissed).not.toHaveBeenCalled();
  });

  it('disables both buttons and blocks native dismissal while saving', async () => {
    const { dialog, confirm, cancel, dismissed } = await setup({}, [score, batch], true);
    expect(confirm.disabled && cancel.disabled).toBe(true);
    dialog.dispatchEvent(new Event('cancel', { cancelable: true }));
    expect(dismissed).not.toHaveBeenCalled();
  });

  it('announces expiry and leaves cancellation available', async () => {
    vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout'] });
    const { dialog, confirm, fixture, cancel, dismissed } = await setup();
    await vi.advanceTimersByTimeAsync(60_000);
    await fixture.whenStable();
    expect(dialog.querySelector('[role=alert]')?.textContent).toContain('settingsPreview.expired');
    expect(confirm.disabled).toBe(true);
    cancel.click();
    expect(dismissed).toHaveBeenCalledOnce();
  });

  it('rechecks the deadline on confirm even if a background tab delayed the expiry timer', async () => {
    const { confirm, confirmed } = await setup();
    vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 61_000);
    confirm.click();
    expect(confirmed).not.toHaveBeenCalled();
  });

  it.each([
    { reason: 'missing', entries: [score] },
    { reason: 'locked', entries: [score, { ...batch, source: 'LOCKED' as const }] },
    { reason: 'protected', entries: [score, { ...batch, access: 'SECRET' as const }] },
  ])('rejects a batch with a $reason entry', async ({ entries }) => {
    const { dialog, confirm } = await setup({}, entries);
    expect(dialog.querySelector('article')).toBeNull();
    expect(confirm.disabled).toBe(true);
  });
});
