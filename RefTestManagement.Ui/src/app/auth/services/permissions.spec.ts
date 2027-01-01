import { HttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { BehaviorSubject, defer, of, Subject, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Permissions } from '../models/permissions';
import { Auth } from './auth';
import { PermissionsService } from './permissions';

describe('PermissionsService', () => {
  let getPermissions: ReturnType<typeof vi.fn>;
  let permissionRequests: number;

  beforeEach(() => {
    vi.useFakeTimers();
    permissionRequests = 0;
    getPermissions = vi.fn().mockReturnValue(
      defer(() => {
        permissionRequests += 1;
        return of(permissionRequests === 1 ? ['ref-tests:view-list'] : []);
      }),
    );
    TestBed.configureTestingModule({
      providers: [
        PermissionsService,
        { provide: HttpClient, useValue: { get: getPermissions } },
        { provide: Auth, useValue: { isAuthenticated$: of(true) } },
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
    expect(getPermissions).toHaveBeenCalledWith('/Account/Permissions', {
      headers: { 'Cache-Control': 'no-store', 'ngsw-bypass': 'true' },
    });
    expect(permissionRequests).toBe(1);
    expect(service.permissions()).toEqual(['ref-tests:view-list']);

    await vi.advanceTimersByTimeAsync(60_000);
    expect(permissionRequests).toBe(2);
    expect(service.permissions()).toEqual([]);
  });

  it('cancels old manual permission refreshes on logout and waits for the next authenticated snapshot', async () => {
    const auth = new BehaviorSubject(true);
    const stale = new Subject<string[]>();
    const latest = new Subject<string[]>();
    TestBed.overrideProvider(Auth, { useValue: { isAuthenticated$: auth } });
    const pending = [stale, latest];
    getPermissions.mockReturnValue(defer(() => pending.shift() ?? of([])));
    const service = TestBed.inject(PermissionsService);
    await vi.advanceTimersByTimeAsync(0);
    stale.next(['settings:view']);
    expect(service.hasPermission(Permissions.Settings.View)).toBe(true);
    service.refresh();
    expect(stale.observed).toBe(false);
    auth.next(false);
    expect(latest.observed).toBe(false);
    latest.next(['superadmin']);
    service.refresh();
    expect(service.permissions()).toEqual([]);
    auth.next(true);
    expect(service.permissions()).toBeUndefined();
    await vi.advanceTimersByTimeAsync(0);
    expect(service.permissions()).toEqual([]);
  });

  it.each([
    { grant: 'settings:view', view: true, edit: false },
    { grant: 'settings:edit', view: false, edit: true },
    { grant: 'settings:*', view: true, edit: true },
    { grant: 'superadmin', view: true, edit: true },
    { grant: 'audit-logs:*', view: false, edit: false },
  ])('resolves settings access for $grant', async ({ grant, view, edit }) => {
    getPermissions.mockReturnValue(of([grant]));
    const service = TestBed.inject(PermissionsService);
    await vi.advanceTimersByTimeAsync(0);
    expect(service.hasPermission(Permissions.Settings.View)).toBe(view);
    expect(service.hasPermission(Permissions.Settings.Edit)).toBe(edit);
  });

  it.each([
    { grant: 'templates:view', view: true, edit: false },
    { grant: 'templates:edit', view: false, edit: true },
    { grant: 'templates:*', view: true, edit: true },
    { grant: 'participant-groups:*', view: false, edit: false },
    { grant: 'superadmin', view: true, edit: true },
    { grant: 'settings:*', view: false, edit: false },
    { grant: 'ref-tests:*', view: false, edit: false },
  ])('keeps template grants independent for $grant', async ({ grant, view, edit }) => {
    getPermissions.mockReturnValue(of([grant]));
    const service = TestBed.inject(PermissionsService);
    await vi.advanceTimersByTimeAsync(0);
    expect(service.hasPermission(Permissions.Templates.View)).toBe(view);
    expect(service.hasPermission(Permissions.Templates.Edit)).toBe(edit);
  });

  it.each([
    { grant: 'participant-groups:view', view: true, edit: false },
    { grant: 'participant-groups:edit', view: false, edit: true },
    { grant: 'participant-groups:*', view: true, edit: true },
    { grant: 'superadmin', view: true, edit: true },
    { grant: 'templates:*', view: false, edit: false },
    { grant: 'ref-tests:*', view: false, edit: false },
    { grant: 'settings:*', view: false, edit: false },
    { grant: 'audit-logs:*', view: false, edit: false },
  ])('keeps participant group grants independent for $grant', async ({ grant, view, edit }) => {
    getPermissions.mockReturnValue(of([grant]));
    const service = TestBed.inject(PermissionsService);
    await vi.advanceTimersByTimeAsync(0);
    expect(service.hasPermission(Permissions.ParticipantGroups.View)).toBe(view);
    expect(service.hasPermission(Permissions.ParticipantGroups.Edit)).toBe(edit);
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
