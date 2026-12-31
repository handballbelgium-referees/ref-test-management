import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Subject } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { GetAuditLogsGQL } from '../../../graphql/generated';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';
import { AuditLogData } from './audit-log-data';

describe('Audit browser access', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('discards the first page when a later page is denied', async () => {
    const responses = new Subject<unknown>();
    const error = { errors: [{ extensions: { code: 'FEATURE_DISABLED' } }] };
    const refresh = vi.fn().mockResolvedValue(undefined);
    const watch = { valueChanges: responses, fetchMore: vi.fn().mockRejectedValue(error) };
    TestBed.configureTestingModule({ providers: [
      AuditLogData,
      { provide: Auth, useValue: { user: () => ({ sub: 'staff' }) } },
      { provide: PermissionsService, useValue: { hasPermission: () => true } },
      { provide: FeatureCapabilities, useValue: { has: () => true, refresh } },
      { provide: GetAuditLogsGQL, useValue: { watch: () => watch } },
    ] });
    const data = TestBed.inject(AuditLogData);
    TestBed.tick();
    responses.next({ data: { auditLogs: { totalCount: 2, pageInfo: { hasNextPage: true } } }, loading: false });
    expect(data.queryResult().data?.totalCount).toBe(2);
    data.loadMore();
    await vi.waitFor(() => expect(refresh).toHaveBeenCalledWith(true));
    expect(data.queryResult().data).toBeNull();
    expect(data.loadMoreError()).toBeNull();
  });

  it('gates the watch and discards late data after feature or grant loss', () => {
    const enabled = signal(false);
    const granted = signal(true);
    const responses = new Subject<unknown>();
    const watch = vi.fn(() => ({ valueChanges: responses, refetch: vi.fn() }));
    TestBed.configureTestingModule({ providers: [
      AuditLogData,
      { provide: Auth, useValue: { user: () => ({ sub: 'staff' }) } },
      { provide: PermissionsService, useValue: { hasPermission: granted } },
      { provide: FeatureCapabilities, useValue: { has: enabled } },
      { provide: GetAuditLogsGQL, useValue: { watch } },
    ] });
    const data = TestBed.inject(AuditLogData);
    TestBed.tick();
    data.retry();
    expect(watch).not.toHaveBeenCalled();
    enabled.set(true);
    TestBed.tick();
    expect(watch).toHaveBeenCalledWith(expect.objectContaining({ fetchPolicy: 'no-cache' }));
    const response = { data: { auditLogs: { totalCount: 2 } }, loading: false };
    responses.next(response);
    expect(data.queryResult().data?.totalCount).toBe(2);

    enabled.set(false);
    expect(data.queryResult().data).toBeNull();
    TestBed.tick();
    expect(responses.observed).toBe(false);
    responses.next(response);
    granted.set(false);
    enabled.set(true);
    TestBed.tick();
    expect(watch).toHaveBeenCalledOnce();
    expect(data.queryResult().data).toBeNull();
    granted.set(true);
    TestBed.tick();
    expect(watch).toHaveBeenCalledTimes(2);
    expect(data.queryResult().data).toBeNull();
  });
});
