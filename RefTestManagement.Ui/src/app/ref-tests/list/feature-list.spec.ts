import { computed, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { of, Subject } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { GetRefTestTitlesGQL } from '../../../../graphql/generated';
import { Permissions } from '../../auth/models/permissions';
import { Auth } from '../../auth/services/auth';
import { PermissionsService } from '../../auth/services/permissions';
import { Banner } from '../../services/banner';
import { FeatureAction, FeatureCapabilities, ReportFormat } from '../../services/feature-capabilities';
import { LanguageConfig } from '../../services/language-config';
import { RefTestData } from '../services/ref-test-data';
import { ListRefTests } from './list-ref-tests';
import { RefTestNode } from './services/types';

const row: RefTestNode = {
  id: 'one', title: null, firstName: '', lastName: '', name: '', email: '', invitationSent: false,
  sendInvitationsAutomatically: false, sendResultsAutomatically: false, status: 'COMPLETED',
  createdAt: '2030-01-01T10:00:00Z', numberOfQuestions: 2, maxTimeInMinutes: 45,
  scheduledAt: null, schedule: null, startedAt: null, completedAt: null, questionTotal: 2,
};

function render() {
  const lifecycle = new EventTarget();
  const on = (name: string) => (listener: () => void) => {
    lifecycle.addEventListener(name, listener);
    return () => lifecycle.removeEventListener(name, listener);
  };
  const retire = () => {
    lifecycle.dispatchEvent(new Event('suspend'));
    lifecycle.dispatchEvent(new Event('retire'));
  };
  const rows = signal<RefTestNode[]>([row, { ...row, id: 'two', status: 'PENDING_APPROVAL' }]);
  const denied = signal<string[]>([]);
  const disabled = signal<FeatureAction[]>([]);
  const reportFormats = signal<readonly ReportFormat[]>(['PDF', 'XLSX']);
  const titles = new Subject<unknown>();
  const watch = vi.fn(() => ({ valueChanges: titles }));
  const data = {
    accessLost: signal(false), canViewResults: signal(true), manualUpdates: signal(false),
    loading: signal(false), queryError: signal(null), canLoadMore: signal(false),
    showPerformanceWarning: signal(false), isAtMaxCapacity: signal(false),
    queryResult: computed(() => ({ data: { refTests: {
      edges: rows().map(node => ({ node })), totalCount: rows().length,
    } } })),
    statusCounts: signal({ all: 2, completed: 1, pendingApproval: 1, pending: 0, inProgress: 0, expired: 0, rejected: 0 }),
    subscribeToRefTestUpdates: vi.fn(), refreshSchedules: vi.fn(),
    generateReport: vi.fn(), approveRefTests: vi.fn(), deleteRefTests: vi.fn(), resetRefTests: vi.fn(),
    sendInvitations: vi.fn(), sendResults: vi.fn(), reviveRefTests: vi.fn(),
  };
  TestBed.configureTestingModule({
    imports: [ListRefTests],
    providers: [
      provideRouter([]), provideTranslateService({ fallbackLang: 'en' }),
      { provide: Auth, useValue: { session: { onSuspend: on('suspend'), onRetire: on('retire') } } },
      { provide: LanguageConfig, useValue: { getAvailableLanguages: () => of([]) } },
      { provide: PermissionsService, useValue: {
        hasPermission: (key: string) => !denied().includes(key), refresh: vi.fn(),
      } },
      { provide: FeatureCapabilities, useValue: {
        has: (action: FeatureAction) => !disabled().includes(action), status: signal('ready'), reportFormats,
      } },
      { provide: GetRefTestTitlesGQL, useValue: { watch } },
      { provide: RefTestData, useValue: data },
    ],
  });
  TestBed.inject(TranslateService).use('en');
  const fixture = TestBed.createComponent(ListRefTests);
  const component = fixture.componentInstance;
  const root = fixture.nativeElement as HTMLElement;
  const manager = component['operationManager'];
  const selection = component['selectionManager'];
  const select = (id: string) => component['toggleRefTestSelection'](id);
  fixture.detectChanges();
  return { fixture, root, component, manager, selection, select, data, rows, disabled, denied, reportFormats, watch, titles, retire };
}

describe('List feature boundaries', () => {
  afterEach(() => {
    TestBed.resetTestingModule();
    document.body.style.overflow = '';
  });

  it('discards the open report, isolated messages and pending search on retirement', () => {
    vi.useFakeTimers();
    try {
      const { component, manager, data, retire, fixture, root } = render();
      component['toggleSelectAll']();
      const dialog = manager.generateReportDialog;
      dialog.initiate();
      expect(dialog.show()).toBe(true);
      dialog.bannerManager().error('previous');
      fixture.detectChanges();
      expect(root.querySelector('app-generate-report-dialog dd')).not.toBeNull();
      component['onSearchInput']({ target: { value: 'previous' } } as unknown as Event);
      retire();
      component['confirmGenerateReport']();
      vi.advanceTimersByTime(1_000);
      fixture.detectChanges();
      expect(dialog.show()).toBe(false);
      expect(dialog.initialData()).toBeUndefined();
      expect(dialog.bannerManager().banners()).toEqual([]);
      expect(manager.reportFormats()).toEqual([]);
      expect(component['filterState'].filter().searchTerm).toBe('');
      expect(data.generateReport).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('guards empty, toolbar and direct creation, keeping manual refresh and ordinary list access', () => {
    const { rows, disabled, denied, fixture, root, component, data } = render();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    rows.set([]);
    data.manualUpdates.set(true);
    disabled.set(['CreateStandalone']);
    fixture.detectChanges();
    expect(root.textContent).toContain('examDirectory.manualUpdates');
    expect(root.textContent).not.toContain('ref_tests.list.empty.action');
    expect(root.textContent).not.toContain('ref_tests.list.create_new');
    component['navigateToCreate']();
    disabled.set(['SubmitForApproval']);
    denied.set([Permissions.RefTests.Approve]);
    component['navigateToCreate']();
    expect(navigate).not.toHaveBeenCalled();
    denied.set([]);
    component['navigateToCreate']();
    expect(navigate).toHaveBeenCalledWith(['/ref-tests/create']);
  });

  it('restores customized columns after the operator re-enables preferences', () => {
    const { component, disabled, fixture, root } = render();
    const columns = component['columnVisibility'];
    const defaults = new Set(columns.visibleColumns());
    columns.toggleColumn('score');
    columns.toggleColumnMenu();
    disabled.set(['ColumnPreferences']);
    fixture.detectChanges();
    expect(root.querySelector('app-column-visibility-menu')).toBeNull();
    expect(columns.showColumnMenu()).toBe(false);
    expect(columns.visibleColumns()).toEqual(defaults);
    columns.toggleColumn('score');
    disabled.set([]);
    fixture.detectChanges();
    expect(columns.isColumnVisible('score')).toBe(false);
    expect(root.querySelector('app-column-visibility-menu')).not.toBeNull();
  });

  it('cancels the optional titles watch on feature or grant loss and ignores delayed choices', async () => {
    const { component, disabled, denied, fixture, root, titles, watch } = render();
    const search = () => root.querySelector<HTMLInputElement>('app-title-filter input');
    search()!.dispatchEvent(new Event('focus'));
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    disabled.set(['SuggestTitles']);
    fixture.detectChanges();
    expect(titles.observed).toBe(false);
    expect(search()).toBeNull();
    component['setTitleFilter']('expired');
    expect(component['filterState'].filter().titleValue).toBeUndefined();
    disabled.set([]);
    denied.set([Permissions.RefTests.ViewTitles]);
    fixture.detectChanges();
    expect(search()).toBeNull();
  });

  it('stops stale batches, preserves single approval and blocks a selection not in the current page', () => {
    const { disabled, select, component, manager, data, fixture, selection, rows } = render();
    component['toggleSelectAll']();
    manager.approveDialog.initiate();
    expect(manager.approveDialog.show()).toBe(true);
    disabled.set(['BulkActions', 'RequestReports']);
    component['confirmApprove']();
    fixture.detectChanges();
    expect(data.approveRefTests).not.toHaveBeenCalled();
    expect(selection.selectedCount()).toBe(0);
    component['toggleSelectAll']();
    expect(selection.selectedCount()).toBe(0);
    select('one');
    select('two');
    expect([...selection.selectedIds()]).toEqual(['two']);
    manager.approveDialog.initiate();
    component['confirmApprove']();
    expect(data.approveRefTests.mock.calls[0][0]).toEqual(['two']);
    manager.deleteDialog.initiate();
    rows.set([row]);
    component['confirmDelete']();
    expect(data.deleteRefTests).not.toHaveBeenCalled();
  });

  it('rechecks feature restrictions on desktop, mobile, open dialogs and direct confirmations', () => {
    const { disabled, select, fixture, root, manager, component, data, denied } = render();
    select('one');
    manager.sendResultsDialog.initiate();
    disabled.set(['DispatchResults']);
    fixture.detectChanges();
    expect(root.querySelector('app-send-results-dialog')?.textContent).toContain('featureAccess.paused');
    disabled.set(['RequestResults', 'DeleteTests', 'RequestInvitations']);
    component['confirmSendResults']();
    fixture.detectChanges();
    expect(data.sendResults).not.toHaveBeenCalled();
    expect(manager.sendResultsDialog.show()).toBe(false);
    root.querySelector<HTMLButtonElement>('app-ref-test-actions button[aria-expanded]')!.click();
    fixture.detectChanges();
    const actions = root.querySelector('app-ref-test-actions')!;
    expect(actions.textContent).not.toMatch(/actions\.(delete|send_invitation|send_result)/);
    manager.deleteDialog.initiate();
    expect(manager.deleteDialog.show()).toBe(false);
    disabled.set([]);
    manager.deleteDialog.initiate();
    denied.set([Permissions.RefTests.Delete]);
    component['confirmDelete']();
    expect(data.deleteRefTests).not.toHaveBeenCalled();
  });

  it('does not rotate a delivered link during a pause, or fall back from a reviewed hard reset to soft', () => {
    const { rows, select, fixture, manager, disabled, component, data, root } = render();
    rows.set([{ ...row, invitationSent: true }]);
    select('one');
    disabled.set(['SoftReset', 'RotateLink']);
    manager.resetDialog.initiate();
    fixture.detectChanges();
    const dialog = root.querySelector('app-reset-ref-tests-dialog')!;
    expect(dialog.querySelectorAll('input[type=radio]')).toHaveLength(1);
    expect(dialog.textContent).toContain('dialogs.reset.hard_reset');
    disabled.set(['DispatchInvitations']);
    component['confirmReset']({ resetType: 'HARD', regenerateToken: true });
    expect(data.resetRefTests).not.toHaveBeenCalled();
    expect(manager.resetDialog.show()).toBe(false);
    expect(manager.resetChoices()).toMatchObject({ soft: true, hard: false, rotate: false });
    manager.resetDialog.initiate();
    component['confirmReset']({ resetType: 'SOFT', regenerateToken: true });
    expect(data.resetRefTests).not.toHaveBeenCalled();
  });

  for (const formats of [['PDF'], ['XLSX'], ['PDF', 'XLSX']] as const) {
    it('reviews and sends only ' + formats.join(' + ') + ' independently of bulk changes', () => {
      const { component, fixture, root, disabled, reportFormats, data, manager } = render();
      disabled.set(['BulkActions']);
      reportFormats.set(formats);
      component['toggleSelectAll']();
      manager.generateReportDialog.initiate();
      fixture.detectChanges();
      const labels = Array.from(root.querySelectorAll('app-generate-report-dialog dd'), node => node.textContent?.trim());
      expect(labels).toEqual(formats.map(format => format === 'PDF' ? 'featureAccess.pdf' : 'featureAccess.excel'));
      component['confirmGenerateReport']();
      expect(data.generateReport.mock.calls[0][3]).toEqual(formats);
    });
  }

  it('requires a new report review after a format change even before effects run', () => {
    const { component, reportFormats, manager, data } = render();
    component['toggleSelectAll']();
    manager.generateReportDialog.initiate();
    reportFormats.set(['XLSX']);
    component['confirmGenerateReport']();
    expect(manager.generateReportDialog.show()).toBe(false);
    expect(data.generateReport).not.toHaveBeenCalled();
    expect(TestBed.inject(Banner).banners().some(item => item.message === 'featureAccess.reportChanged')).toBe(true);
    manager.generateReportDialog.initiate();
    component['confirmGenerateReport']();
    expect(data.generateReport.mock.calls[0][3]).toEqual(['XLSX']);
  });
});
