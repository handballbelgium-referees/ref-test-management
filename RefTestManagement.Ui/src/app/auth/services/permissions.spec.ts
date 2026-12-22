import { HttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { defer, map, Observable, of, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PermissionsService } from './permissions';

describe('PermissionsService', () => {
  let getPermissions: ReturnType<typeof vi.fn<() => Observable<unknown>>>;
  let permissionRequests: number;

  beforeEach(() => {
    vi.useFakeTimers();
    permissionRequests = 0;
    getPermissions = vi.fn<() => Observable<unknown>>().mockReturnValue(
      defer(() => {
        permissionRequests += 1;
        return of(permissionRequests === 1 ? ['ref-tests:view-list'] : []);
      }),
    );
    TestBed.configureTestingModule({
      providers: [
        PermissionsService,
        { provide: HttpClient, useValue: { get: (url: string) =>
          url.endsWith('/Session') ? getPermissions().pipe(map(permissions =>
            ({ user: { sub: 'one', name: 'Fixture' }, permissions }))) : of(true) } },
      ],
    });
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  it('refreshes permissions every minute while authenticated', async () => {
    const service = TestBed.inject(PermissionsService);

    await vi.advanceTimersByTimeAsync(0);
    expect(getPermissions).toHaveBeenCalledTimes(1);
    expect(permissionRequests).toBe(1);
    expect(service.permissions()).toEqual(['ref-tests:view-list']);

    await vi.advanceTimersByTimeAsync(60_000);
    expect(permissionRequests).toBe(2);
    expect(service.permissions()).toEqual([]);
  });

  it('fails closed on malformed grants and rechecks wildcards on refresh', () => {
    getPermissions.mockReturnValueOnce(of(['ref-tests:*'])).mockReturnValueOnce(of([42]));
    const service = TestBed.inject(PermissionsService);
    expect(service.hasPermission('ref-tests:view-list')).toBe(true);
    service.refresh();
    expect(service.permissions()).toEqual([]);
    expect(service.hasPermission('ref-tests:view-list')).toBe(false);
  });

  it('clears permissions when a refresh request fails', async () => {
    getPermissions.mockReturnValue(
      defer(() => {
        permissionRequests += 1;
        return permissionRequests === 1
          ? of(['ref-tests:view-list'])
          : throwError(() => new Error('unavailable'));
      }),
    );
    const service = TestBed.inject(PermissionsService);

    await vi.advanceTimersByTimeAsync(0);
    expect(service.permissions()).toEqual(['ref-tests:view-list']);

    await vi.advanceTimersByTimeAsync(60_000);
    expect(service.permissions()).toEqual([]);
  });
});
