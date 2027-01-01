import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Subject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { GetAuditLogsGQL } from '../../../../graphql/generated';
import { AuditLogData } from '../../audit-logs/audit-log-data';
import { FeatureCapabilities } from '../../services/feature-capabilities';
import { Permissions } from '../models/permissions';
import { StaffSession } from './staff-session';

describe('Staff view ownership', () => {
  const page = { loading: false, data: { auditLogs: {
    totalCount: 2, pageInfo: { hasNextPage: true, endCursor: 'first' },
  } } };
  const filter = { streamId: { eq: 'fixture' } };
  let http: HttpTestingController;
  let session: StaffSession;
  let data: AuditLogData;
  const makeWatch = () => ({
    valueChanges: new Subject<unknown>(),
    fetchMore: vi.fn(),
    setVariables: vi.fn(),
    refetch: vi.fn(),
  });
  const watch = vi.fn(makeWatch);

  function respond(marker = 'A', grants = [Permissions.AuditLogs.View]) {
    http.expectOne('/Account/Session').flush({ version: 1, marker: marker.repeat(64) });
    if (marker === 'A') {
      http.expectOne('/Account/User').flush({ sub: 'staff', name: 'A' });
      http.expectOne('/Account/Permissions').flush(grants);
    }
  }

  beforeEach(async () => {
    watch.mockClear();
    vi.useFakeTimers();
    vi.stubGlobal('BroadcastChannel', undefined);
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(), AuditLogData,
      { provide: FeatureCapabilities, useValue: { has: () => true } },
      { provide: GetAuditLogsGQL, useValue: { watch } },
    ] });
    http = TestBed.inject(HttpTestingController);
    session = TestBed.inject(StaffSession);
    respond();
    await vi.advanceTimersByTimeAsync(0);
    data = TestBed.inject(AuditLogData);
    TestBed.tick();
    data.applyFilter(filter);
    data.applyFullSort('actor', 'ASC');
    watch.mock.results[0].value.valueChanges.next(page);
    expect(data.queryResult().data?.totalCount).toBe(2);
  });

  afterEach(() => {
    http.verify();
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it('keeps audit filters on renewal and reconciles just once on return', async () => {
    const renewal = session.verify();
    respond();
    await renewal;
    TestBed.tick();
    expect(watch).toHaveBeenCalledOnce();
    expect(data.queryResult().data?.totalCount).toBe(2);
    window.dispatchEvent(new Event('offline'));
    expect(watch.mock.results[0].value.valueChanges.observed).toBe(false);
    expect(data.queryResult().data).toBeNull();
    TestBed.tick();
    expect(data.filter()).toEqual(filter);
    window.dispatchEvent(new Event('online'));
    respond();
    await vi.advanceTimersByTimeAsync(0);
    TestBed.tick();
    expect(watch).toHaveBeenCalledTimes(2);
    expect(watch).toHaveBeenLastCalledWith(expect.objectContaining({
      variables: { first: 20, where: filter, order: [{ actor: 'ASC' }] },
    }));
  });

  it('forgets audit filters and rows when only the audit grant is revoked', async () => {
    window.dispatchEvent(new Event('offline'));
    TestBed.tick();
    expect(data.filter()).toEqual(filter);
    window.dispatchEvent(new Event('online'));
    respond('A', []);
    await vi.advanceTimersByTimeAsync(0);
    TestBed.tick();
    expect(data.available()).toBe(false);
    expect(data.filter()).toBeNull();
    expect(data.sortField()).toBe('seqId');
    expect(watch.mock.results[0].value.valueChanges.observed).toBe(false);
    const restore = session.verify();
    respond();
    await restore;
    TestBed.tick();
    expect(watch).toHaveBeenCalledTimes(2);
    expect(watch).toHaveBeenLastCalledWith(expect.objectContaining({
      variables: { first: 20, where: null, order: [{ seqId: 'DESC' }] },
    }));
    expect(data.queryResult().data).toBeNull();
  });

  it('cannot merge a late audit page or retain its error or filters after sign-in changes', async () => {
    const first = watch.mock.results[0].value;
    let reject!: (error: unknown) => void;
    first.fetchMore.mockReturnValue(new Promise<void>((_, fail) => { reject = fail; }));
    data.loadMore();
    expect(data.loadingMore()).toBe(true);
    const changed = session.verify();
    respond('B');
    await changed;
    expect(first.valueChanges.observed).toBe(false);
    const previous = { auditLogs: {} };
    expect(first.fetchMore.mock.calls[0][0].updateQuery(previous, { fetchMoreResult: page.data })).toBe(previous);
    first.valueChanges.next(page);
    reject({ status: 403 });
    await vi.advanceTimersByTimeAsync(0);
    TestBed.tick();
    data.retry();
    data.applyFilter(filter);
    expect(first.refetch).not.toHaveBeenCalled();
    expect(watch).toHaveBeenCalledOnce();
    expect(data.filter()).toBeNull();
    expect(data.sortField()).toBe('seqId');
    expect(data.sortDirection()).toBe('DESC');
    expect(data.queryResult().data).toBeNull();
    expect(data.loadingMore()).toBe(false);
    expect(data.loadMoreError()).toBeNull();
    expect(data.queryError()).toBeNull();
  });
});
