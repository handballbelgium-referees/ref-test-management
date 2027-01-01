import { TestBed } from '@angular/core/testing';
import { Component, signal } from '@angular/core';
import {
  ActivatedRouteSnapshot,
  CanActivateFn,
  provideRouter,
  Router,
  RouterOutlet,
  RouterStateSnapshot,
  UrlTree,
} from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { firstValueFrom, Observable, of } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { routes } from '../../app.routes';
import { FeatureCapabilities } from '../../services/feature-capabilities';
import { Permissions } from '../models/permissions';
import { Auth } from '../services/auth';
import { PermissionsService } from '../services/permissions';
import { authGuard } from './auth-guard';
import { permissionGuard } from './permission-guard';

@Component({ template: '<router-outlet />', imports: [RouterOutlet] })
class StaffTabs {}

@Component({ template: '' })
class Destination {}

describe('permissionGuard', () => {
  const permissions = signal<string[] | undefined>(undefined);

  function setup(fresh = true) {
    const verify = vi.fn().mockResolvedValue(fresh);
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: Auth, useValue: {
          authenticationState$: of({ status: 'authenticated' }),
          session: { verify, fresh: () => fresh, phase: () => fresh ? 'ready' : 'unavailable' },
        } },
        {
          provide: PermissionsService,
          useValue: {
            permissions,
            hasPermission: (p: string) => permissions()?.includes(p) ?? false,
          },
        },
      ],
    });
    return verify;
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

  it('does not allow retained grants on a locked document', async () => {
    setup(false);
    permissions.set(['ref-tests:read']);
    expect(serialize(await firstValueFrom(runGuard()))).toBe('/');
  });

  it('rechecks the reused detail parent as well as the questions tab', async () => {
    const parent = routes.find(route => route.path === 'ref-tests/:id')!;
    const { ViewDetail, ViewDetailQuestions } = Permissions.RefTests;
    permissions.set([ViewDetail, ViewDetailQuestions]);
    const verify = setup();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([
          { path: '', component: Destination },
          {
            path: parent.path,
            canActivate: parent.canActivate,
            runGuardsAndResolvers: parent.runGuardsAndResolvers,
            component: StaffTabs,
            children: parent.children!.filter(route => route.loadComponent)
              .map(({ path, canActivate }) => ({ path, canActivate, component: Destination })),
          },
        ]),
        { provide: FeatureCapabilities, useValue: {
          status: signal('ready'), refresh: () => Promise.resolve(), has: () => true,
        } },
      ],
    });
    const harness = await RouterTestingHarness.create('/ref-tests/item/details');
    const router = TestBed.inject(Router);
    expect(verify).toHaveBeenCalledOnce();
    await harness.navigateByUrl('/ref-tests/item/questions');
    expect(router.url).toBe('/ref-tests/item/questions');
    expect(verify).toHaveBeenCalledTimes(2);
    permissions.set([ViewDetailQuestions]);
    await harness.navigateByUrl('/ref-tests/item/details');
    expect(router.url).toBe('/');
    permissions.set([ViewDetail]);
    await harness.navigateByUrl('/ref-tests/item/questions');
    expect(router.url).toBe('/');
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
