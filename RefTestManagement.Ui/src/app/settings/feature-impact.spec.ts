import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { firstValueFrom } from 'rxjs';
import { describe, expect, it } from 'vitest';
import { FeatureImpact } from './feature-impact';
import type { FeatureQueues, FeatureState, SettingEntry } from './settings-catalog';

const dispatch: FeatureState = {
  subgroup: 'Reporting', configured: false, available: false, requires: [], anyOf: [], blockedBy: [],
  timing: 'DISPATCH', existing: 'KEEP_COMMITMENTS', queue: 'REQUIRE_NEW_REPORT', queueId: 'FEATURE_DISPATCH_REPORTS',
};
const request: FeatureState = {
  ...dispatch, configured: true, requires: ['FEATURE_DISPATCH_REPORTS'], blockedBy: ['FEATURE_DISPATCH_REPORTS'],
  anyOf: ['FEATURE_REPORT_PDF', 'FEATURE_REPORT_EXCEL'], timing: 'ADMISSION', queue: 'KEEP_QUEUED',
};
const base: SettingEntry = {
  feature: dispatch, key: 'Features:DispatchReports', group: 'Features', access: 'LIVE', kind: 'BOOLEAN',
  consumer: 'BOTH', impact: 'FEATURE', id: 'FEATURE_DISPATCH_REPORTS', minimum: null, maximum: null, unit: null,
  source: 'LOCKED', inheritedSource: 'FILE', hasOverride: false, effective: null, inherited: null,
};
const queues: FeatureQueues = {
  observedAtUtc: '2031-02-01T10:00:00Z',
  categories: [{ id: 'FEATURE_DISPATCH_REPORTS', pending: 5, held: 4, processing: 2 }],
};

async function setup() {
  TestBed.configureTestingModule({ imports: [FeatureImpact], providers: [provideTranslateService()] });
  const i18n = TestBed.inject(TranslateService);
  i18n.setTranslation('en', {
    settingsCatalog: { label: {
      Features_CreateStandalone: 'Standalone', Features_CreateSessions: 'Sessions',
      Features_DispatchReports: 'Send reports', Features_ReportPdf: 'PDF', Features_ReportExcel: 'Excel',
    } },
    settingsFeatures: { estimate: 'Observed {{time}}', counts: '{{pending}} pending / {{held}} held / {{processing}} active' },
  });
  await firstValueFrom(i18n.use('en'));
  const fixture = TestBed.createComponent(FeatureImpact);
  fixture.componentRef.setInput('entries', [base,
    { ...base, key: 'Features:ReportPdf', id: 'FEATURE_REPORT_PDF' },
    { ...base, key: 'Features:ReportExcel', id: 'FEATURE_REPORT_EXCEL' }]);
  fixture.componentRef.setInput('state', request);
  fixture.detectChanges();
  return { fixture, root: fixture.nativeElement as HTMLElement };
}

describe('FeatureImpact', () => {
  it.each(['KEEP_POLICIES', 'KEEP_COMMITMENTS'] as const)(
    'explains a blocked creation feature until a destination returns, without a mail estimate (%s)', async existing => {
    const { fixture, root } = await setup();
    const destinations = ['FEATURE_CREATE_STANDALONE', 'FEATURE_CREATE_SESSIONS'];
    fixture.componentRef.setInput('entries', [
      { ...base, key: 'Features:CreateStandalone', id: destinations[0] },
      { ...base, key: 'Features:CreateSessions', id: destinations[1] },
    ]);
    const state: FeatureState = {
      ...request, subgroup: 'Creation', requires: [], timing: 'CREATION', existing,
      queue: 'UNCHANGED', queueId: null, anyOf: ['FEATURE_CREATE_STANDALONE', 'FEATURE_CREATE_SESSIONS'],
      blockedBy: ['FEATURE_CREATE_STANDALONE', 'FEATURE_CREATE_SESSIONS'],
    };
    fixture.componentRef.setInput('state', state);
    fixture.componentRef.setInput('queues', queues);
    fixture.detectChanges();
    expect(root.textContent).toContain('Standalone or Sessions');
    expect(root.textContent).toContain('settingsFeatures.existing.' + existing);
    expect(root.textContent).not.toContain('settingsFeatures.queue');
    expect(root.textContent).not.toContain('pending /');
    fixture.componentRef.setInput('before', state);
    fixture.componentRef.setInput('state', { ...state, available: true, blockedBy: [] });
    fixture.detectChanges();
    expect(root.textContent).toContain('settingsFeatures.reactivated');
  });

  it('keeps group management independent of exam creation and mail queues', async () => {
    const { fixture, root } = await setup();
    const state: FeatureState = {
      subgroup: 'Creation', configured: true, available: true, timing: 'STAFF_ACTION',
      existing: 'KEEP_COMMITMENTS', queue: 'UNCHANGED', queueId: null, blockedBy: [], requires: [], anyOf: [],
    };
    fixture.componentRef.setInput('state', state);
    fixture.componentRef.setInput('queues', queues);
    fixture.detectChanges();
    expect(root.textContent).toContain('settingsFeatures.existing.KEEP_COMMITMENTS');
    expect(root.textContent).not.toContain('settingsFeatures.anyOf');
    expect(root.textContent).not.toContain('settingsFeatures.blockedBy');
    expect(root.textContent).not.toContain('settingsFeatures.queue');
    expect(root.textContent).not.toContain('pending /');
  });

  it('names the blocked dependency and alternatives, with an explicit missing estimate', async () => {
    const { root } = await setup();
    expect(root.textContent).toContain('settingsFeatures.blockedBy');
    expect(root.textContent).toContain('Send reports');
    expect(root.textContent).toContain('PDF or Excel');
    expect(root.textContent).toContain('settingsFeatures.existing.KEEP_COMMITMENTS');
    expect(root.textContent).toContain('settingsFeatures.queue.KEEP_QUEUED');
    expect(root.textContent).toContain('settingsFeatures.queueUnavailable');
    expect(root.textContent).not.toContain('FEATURE_DISPATCH_REPORTS');
  });

  it('marks a dormant choice as reactivated and shows only its own Brussels-time estimate', async () => {
    const { fixture, root } = await setup();
    fixture.componentRef.setInput('before', request);
    fixture.componentRef.setInput('state', { ...request, available: true, blockedBy: [] });
    fixture.componentRef.setInput('queues', queues);
    fixture.detectChanges();
    expect(root.textContent).toContain('settingsFeatures.reactivated');
    expect(root.textContent).not.toContain('settingsFeatures.blockedBy');
    expect(root.textContent).toContain('5 pending / 4 held / 2 active');
    expect(root.textContent).toContain('11:00:00');
    fixture.componentRef.setInput('queues', { ...queues, categories: [] });
    fixture.detectChanges();
    expect(root.textContent).toContain('settingsFeatures.queueUnavailable');
    expect(root.textContent).not.toContain('5 pending');
  });
});
