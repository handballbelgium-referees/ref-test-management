import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { BehaviorSubject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { GetAuditLogsGQL } from '../../../graphql/generated';
import { PermissionsService } from '../auth/services/permissions';
import { Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { FeatureCapabilities } from '../services/feature-capabilities';
import { AuditLogData } from './audit-log-data';
import { ListAuditLogs } from './list-audit-logs';
import { AuditLogEntry } from './types';

interface IAuditLogsResult {
  data?: {
    auditLogs?: {
      edges: Array<{ node: AuditLogEntry }>;
      pageInfo: { hasNextPage: boolean; endCursor: string | null };
      totalCount: number;
    } | null;
  };
  loading: boolean;
  error?: unknown;
}

describe('ListAuditLogs', () => {
  let results: BehaviorSubject<IAuditLogsResult>;
  let queryRef: {
    valueChanges: BehaviorSubject<IAuditLogsResult>;
    getCurrentResult: () => IAuditLogsResult;
    fetchMore: ReturnType<typeof vi.fn>;
    refetch: ReturnType<typeof vi.fn>;
    setVariables: ReturnType<typeof vi.fn>;
  };
  let fixture: ComponentFixture<ListAuditLogs>;

  beforeEach(() => {
    results = new BehaviorSubject<IAuditLogsResult>({ loading: true });
    queryRef = {
      valueChanges: results,
      getCurrentResult: () => results.value,
      fetchMore: vi.fn(() => Promise.resolve({ data: {} })),
      refetch: vi.fn(() => Promise.resolve({ data: {} })),
      setVariables: vi.fn(),
    };
    TestBed.configureTestingModule({
      imports: [ListAuditLogs],
      providers: [
        provideRouter([]),
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: Auth, useValue: { user: () => ({ sub: 'staff' }) } },
        { provide: FeatureCapabilities, useValue: { has: (action: string) => action === 'AuditBrowser' } },
        { provide: GetAuditLogsGQL, useValue: { watch: vi.fn(() => queryRef) } },
        { provide: PermissionsService, useValue: { hasPermission: (p: string) => p === Permissions.AuditLogs.View } },
      ],
    });
    TestBed.inject(TranslateService).setTranslation(
      'en',
      {
        common: { retry: 'Retry' },
        'audit-logs': {
          title: 'Audit Log',
          subtitle: 'System changes',
          loading: 'Loading audit log...',
          empty: 'No audit log events found',
          filtered_empty: 'No audit log events match these filters.',
          clear_filters: 'Clear filters',
          query_error: 'Could not load the audit log.',
          load_more_error: 'Could not load more audit log events.',
          loadMore: 'Load more',
          showing: 'Showing {{displayed}} of {{total}} event',
          showing_plural: 'Showing {{displayed}} of {{total}} events',
          changes: { show: 'Show details', hide: 'Hide details' },
          entityType: { RefTestTemplate: 'Template', ParticipantGroup: 'Participant group' },
          eventType: {
            ParticipantGroupWithdrawn: 'Consent withdrawn',
            RefTestTemplateCreated: 'Created', RefTestTemplateUpdated: 'Updated', RefTestTemplateRetired: 'Retired',
          },
          field: { templateFields: 'Changed fields', groupMembersAffected: 'Members affected' },
          templateField: { Questions: 'Question selection' },
          filter: {
            title: 'Filters',
            streamIdLabel: 'Id',
            streamIdPlaceholder: 'Id',
            typeLabel: 'Event type',
            actorLabel: 'Actor',
            actorPlaceholder: 'Actor',
            allTypes: 'All event types',
            apply: 'Apply',
            clear: 'Clear',
          },
        },
      },
      true,
    );
    fixture = TestBed.createComponent(ListAuditLogs);
  });

  afterEach(() => TestBed.resetTestingModule());

  it('releases the audit watch and local filters without refreshing on departure', async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    const data = fixture.debugElement.injector.get(AuditLogData);
    data.applyFilter({ streamId: { eq: 'fixture' } });
    data.applySort('actor');
    expect(results.observed).toBe(true);
    fixture.destroy();
    expect(results.observed).toBe(false);
    expect(data.filter()).toBeNull();
    expect(data.sortField()).toBe('seqId');
    data.retry();
    data.applySort('actor');
    expect(queryRef.refetch).not.toHaveBeenCalled();
    expect(data.sortField()).toBe('seqId');
  });

  it('keeps group actions visible to audit viewers without disclosing contacts on either layout', async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    const select = root.querySelector<HTMLSelectElement>('#audit-log-filter-type')!;
    select.value = 'ParticipantGroupWithdrawn';
    select.dispatchEvent(new Event('change'));
    expect(queryRef.setVariables).toHaveBeenLastCalledWith(expect.objectContaining({
      where: { and: [{ type: { eq: 'ParticipantGroupWithdrawn' } }] },
    }));
    const node: AuditLogEntry = {
      seqId: 7, id: 'group-event', streamId: 'group-stream', version: 7, type: 'ParticipantGroupWithdrawn',
      timestamp: '', actorName: 'Verified participant', actorEmail: '',
      headers: JSON.stringify({ entityType: 'ParticipantGroup' }),
      data: JSON.stringify({
        groupId: 'group-stream', revision: 7, reason: 'Withdrawn', count: 2,
        name: 'Hidden', memberId: 'Hidden', email: 'Hidden',
      }),
    };
    results.next({
      loading: false,
      data: { auditLogs: { edges: [{ node }], pageInfo: { hasNextPage: false, endCursor: null }, totalCount: 1 } },
    });
    await fixture.whenStable();
    const table = root.querySelector('app-audit-log-table')!;
    const badges = table.querySelectorAll('app-audit-log-event-badge');
    expect(badges).toHaveLength(2);
    for (const badge of badges) {
      expect(badge.textContent).toContain('Participant group');
      expect(badge.textContent).toContain('Consent withdrawn');
    }
    const show = Array.from(table.querySelectorAll('button')).find(button => button.textContent?.trim() === 'Show details');
    show!.click();
    await fixture.whenStable();
    const details = table.querySelectorAll('app-audit-log-entry-data');
    expect(details).toHaveLength(2);
    for (const detail of details) {
      expect(Array.from(detail.children, child => child.textContent?.trim())).toEqual(['Members affected', '2']);
    }
    expect(table.textContent).not.toContain('Hidden');
    expect(table.querySelector('a')).toBeNull();
  });

  it('lets an audit-only viewer inspect safe template changes while the library is off', async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    const select = root.querySelector<HTMLSelectElement>('select[title="Event type"]')!;
    select.value = 'RefTestTemplateUpdated';
    select.dispatchEvent(new Event('change'));
    expect(queryRef.setVariables).toHaveBeenLastCalledWith(expect.objectContaining({
      where: { and: [{ type: { eq: 'RefTestTemplateUpdated' } }] },
    }));
    const node: AuditLogEntry = {
      seqId: 2, id: 'template-event', streamId: 'template-stream', version: 2, type: 'RefTestTemplateUpdated',
      timestamp: '', actorName: 'System', actorEmail: '',
      headers: JSON.stringify({ entityType: 'RefTestTemplate' }),
      data: JSON.stringify({ templateId: 'template-stream', revision: 2, fields: ['Questions'] }),
    };
    results.next({
      loading: false,
      data: { auditLogs: { edges: [{ node }], pageInfo: { hasNextPage: false, endCursor: null }, totalCount: 1 } },
    });
    await fixture.whenStable();
    const badge = root.querySelector('app-audit-log-event-badge');
    expect(badge?.textContent).toContain('Template');
    expect(badge?.textContent).toContain('Updated');
    const show = Array.from(root.querySelectorAll('button')).find(button => button.textContent?.trim() === 'Show details');
    show!.click();
    await fixture.whenStable();
    expect(root.querySelector('app-audit-log-entry-data')?.textContent).toContain('Question selection');
    expect(root.querySelector('app-audit-log-table a')).toBeNull();
  });

  it('keeps loading, query failure, and a successful empty result distinct and retries failures', async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('Loading audit log...');

    results.next({ loading: false, error: new Error('query failed') });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('Could not load the audit log.');
    expect(fixture.nativeElement.textContent).not.toContain('No audit log events found');
    (fixture.nativeElement.querySelector('[role="alert"] button') as HTMLButtonElement).click();
    expect(queryRef.refetch).toHaveBeenCalledOnce();

    results.next({
      loading: false,
      data: {
        auditLogs: {
          edges: [],
          pageInfo: { hasNextPage: false, endCursor: null },
          totalCount: 0,
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('No audit log events found');
    expect(fixture.nativeElement.textContent).not.toContain(
      'No audit log events match these filters.',
    );
    expect(fixture.nativeElement.textContent).not.toContain('Clear filters');
    expect(fixture.nativeElement.textContent).not.toContain('Could not load the audit log.');
  });

  it('shows a filtered-empty state and clears the filters to refresh the list', async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    const streamIdInput = fixture.nativeElement.querySelector(
      '#audit-log-filter-stream-id',
    ) as HTMLInputElement;
    streamIdInput.value = 'missing-stream';
    streamIdInput.dispatchEvent(new Event('input'));
    fixture.detectChanges();

    const auditData = fixture.debugElement.injector.get(AuditLogData);
    expect(auditData.filter()).not.toBeNull();

    results.next({
      loading: false,
      data: {
        auditLogs: {
          edges: [],
          pageInfo: { hasNextPage: false, endCursor: null },
          totalCount: 0,
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain(
      'No audit log events match these filters.',
    );
    expect(fixture.nativeElement.textContent).not.toContain('No audit log events found');

    const clearButton = Array.from(
      fixture.nativeElement.querySelectorAll('button') as NodeListOf<HTMLButtonElement>,
    ).find((button) => button.textContent?.includes('Clear filters'));
    if (!clearButton) throw new Error('The filtered-empty clear button was not rendered.');
    clearButton.click();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(auditData.filter()).toBeNull();
    expect(streamIdInput.value).toBe('');
    expect(queryRef.setVariables).toHaveBeenLastCalledWith(
      expect.objectContaining({ where: null }),
    );
    expect(fixture.nativeElement.textContent).toContain('No audit log events found');
    expect(fixture.nativeElement.textContent).not.toContain(
      'No audit log events match these filters.',
    );
  });

  it('offers a retry after a later audit-log page fails', async () => {
    const entry: AuditLogEntry = {
      seqId: 1,
      id: 'event-1',
      streamId: 'stream-1',
      version: 1,
      type: 'EntityModified',
      timestamp: '',
      actorName: 'System',
      actorEmail: '',
    };
    results.next({
      loading: false,
      data: {
        auditLogs: {
          edges: [{ node: entry }],
          pageInfo: { hasNextPage: true, endCursor: 'cursor-1' },
          totalCount: 2,
        },
      },
    });
    queryRef.fetchMore.mockRejectedValueOnce(new Error('page failed'));
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    const buttons = Array.from(
      fixture.nativeElement.querySelectorAll('button') as NodeListOf<HTMLButtonElement>,
    );
    const loadMore = buttons.find((button) => button.textContent?.includes('Load more'));
    if (!loadMore) throw new Error('The audit-log pagination button was not rendered.');
    loadMore.click();
    const auditData = fixture.debugElement.injector.get(AuditLogData);
    await vi.waitFor(() => expect(auditData.loadMoreError()).not.toBeNull());
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('Could not load more audit log events.');

    queryRef.fetchMore.mockResolvedValue({ data: {} });
    (fixture.nativeElement.querySelector('[role="alert"] button') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(queryRef.fetchMore).toHaveBeenCalledTimes(2));
    await vi.waitFor(() => expect(auditData.loadMoreError()).toBeNull());
  });
});
