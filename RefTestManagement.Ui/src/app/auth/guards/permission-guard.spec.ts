import { TestBed } from '@angular/core/testing';
import { signal } from '@angular/core';
import {
  ActivatedRouteSnapshot,
  CanActivateFn,
  provideRouter,
  Router,
  RouterStateSnapshot,
  UrlTree,
} from '@angular/router';
import { firstValueFrom, Observable } from 'rxjs';
import { afterEach, describe, expect, it } from 'vitest';
import { routes } from '../../app.routes';
import { Permissions } from '../models/permissions';
import { PermissionsService } from '../services/permissions';
import { authGuard } from './auth-guard';
import { permissionGuard } from './permission-guard';

describe('permissionGuard', () => {
  const permissions = signal<string[] | undefined>(undefined);

  function setup(): void {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        {
          provide: PermissionsService,
          useValue: {
            permissions,
            hasPermission: (p: string) => permissions()?.includes(p) ?? false,
          },
        },
      ],
    });
  }

  afterEach(() => {
    permissions.set(undefined);
    TestBed.resetTestingModule();
  });

  function runGuard(
    guard: CanActivateFn = permissionGuard('ref-tests:read'),
    url = '/ref-tests',
  ): Observable<boolean | UrlTree> {
    return TestBed.runInInjectionContext(
      () =>
        guard({} as ActivatedRouteSnapshot, { url } as RouterStateSnapshot) as Observable<
          boolean | UrlTree
        >,
    );
  }

  function serialize(result: boolean | UrlTree): string {
    return TestBed.inject(Router).serializeUrl(result as UrlTree);
  }

  it.each([
    { grant: Permissions.Settings.View, allowed: true },
    { grant: Permissions.Settings.Edit, allowed: false },
    { grant: Permissions.AuditLogs.View, allowed: false },
  ])('guards a direct settings link for $grant after authentication', async ({ grant, allowed }) => {
    permissions.set([grant]);
    setup();
    const route = routes.find(({ path }) => path === 'settings');
    expect(route?.loadComponent).toBeTypeOf('function');
    expect(route?.canActivate?.[0]).toBe(authGuard);
    const guard = route?.canActivate?.[1] as CanActivateFn;
    expect(guard).toBeTypeOf('function');
    const result = await firstValueFrom(runGuard(guard, '/settings'));
    if (allowed) expect(result).toBe(true);
    else expect(serialize(result)).toBe('/');
  });

  it('guards the group directory independently of creation, score or settings access', async () => {
    setup();
    const route = routes.find(({ path }) => path === 'participant-groups')!;
    expect(route.loadComponent).toBeTypeOf('function');
    expect(route.canActivate![0]).toBe(authGuard);
    const { View, Edit } = Permissions.ParticipantGroups;
    for (const [index, grant] of [View, Edit].entries()) {
      const guard = route.canActivate![index + 1] as CanActivateFn;
      permissions.set([grant === View ? Edit : View, Permissions.RefTests.Create, Permissions.Settings.View]);
      expect(serialize(await firstValueFrom(runGuard(guard, '/participant-groups')))).toBe('/');
      permissions.set([grant]);
      await expect(firstValueFrom(runGuard(guard, '/participant-groups'))).resolves.toBe(true);
    }
  });

  it('allows access when the user holds the permission', async () => {
    permissions.set(['ref-tests:read']);
    setup();
    await expect(firstValueFrom(runGuard())).resolves.toBe(true);
  });

  it('redirects home when the user lacks the permission', async () => {
    permissions.set(['audit-logs:read']);
    setup();
    const result = await firstValueFrom(runGuard());
    expect(result).toBeInstanceOf(UrlTree);
    expect(serialize(result)).toBe('/');
  });

  it('redirects home for a logged-out user with no permissions', async () => {
    permissions.set([]);
    setup();
    const result = await firstValueFrom(runGuard());
    expect(result).toBeInstanceOf(UrlTree);
    expect(serialize(result)).toBe('/');
  });

  it('waits for permissions to load before deciding', async () => {
    setup();
    let settled: boolean | UrlTree | undefined;
    const sub = runGuard().subscribe((r) => (settled = r));
    TestBed.tick();
    expect(settled).toBeUndefined();

    permissions.set(['ref-tests:read']);
    TestBed.tick();
    expect(settled).toBe(true);
    sub.unsubscribe();
  });
});
