import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import {
  ActivatedRouteSnapshot, CanActivateFn, convertToParamMap, provideRouter, Router,
  RouterStateSnapshot, UrlTree,
} from '@angular/router';
import { firstValueFrom, Observable } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { routes } from '../../app.routes';
import { CapabilityStatus, FeatureCapabilities } from '../../services/feature-capabilities';
import { featureGuard } from './feature-guard';

describe('featureGuard', () => {
  afterEach(() => TestBed.resetTestingModule());

  function setup(status: CapabilityStatus, allowed: boolean) {
    const current = signal(status);
    const refresh = vi.fn().mockResolvedValue(undefined);
    const has = vi.fn().mockReturnValue(allowed);
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: FeatureCapabilities, useValue: { status: current, refresh, has } },
      ],
    });
    const check = (guard: CanActivateFn) => TestBed.runInInjectionContext(() => {
      const route = { parent: { paramMap: convertToParamMap({ id: 'item' }) } } as ActivatedRouteSnapshot;
      return firstValueFrom(guard(route, {} as RouterStateSnapshot) as Observable<boolean | UrlTree>);
    });
    return { current, refresh, has, check, router: TestBed.inject(Router) };
  }

  it('waits for the fresh authenticated action and retains permission guards', async () => {
    const { current, refresh, has, check } = setup('loading', true);
    const guards = routes.find(({ path }) => path === 'audit-logs')!.canActivate!;
    expect(guards).toHaveLength(3);
    const result = check(guards[2] as CanActivateFn);
    await vi.waitFor(() => expect(refresh).toHaveBeenCalledTimes(1));
    TestBed.tick();
    expect(has).not.toHaveBeenCalled();
    current.set('ready');
    TestBed.tick();
    await expect(result).resolves.toBe(true);
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(has).toHaveBeenCalledWith('AuditBrowser');
  });

  it.each(['ready', 'anonymous', 'unavailable'] as const)('rejects optional routes while %s without an action', async (status) => {
    const { check, router, refresh } = setup(status, false);
    const result = check(featureGuard('AuditBrowser'));
    await vi.waitFor(() => expect(refresh).toHaveBeenCalledTimes(1));
    TestBed.tick();
    expect(router.serializeUrl(await result as UrlTree)).toBe('/');
  });

  it.each([true, false])('keeps group maintenance separate from import when enabled is %s', async (enabled) => {
    const { check, router, has, refresh } = setup('ready', enabled);
    const guards = routes.find(({ path }) => path === 'participant-groups')!.canActivate!;
    expect(guards).toHaveLength(4);
    const result = check(guards[3] as CanActivateFn);
    await vi.waitFor(() => expect(refresh).toHaveBeenCalledTimes(1));
    TestBed.tick();
    if (enabled) await expect(result).resolves.toBe(true);
    else expect(router.serializeUrl(await result as UrlTree)).toBe('/');
    expect(has).toHaveBeenCalledWith('ManageParticipantGroups');
  });

  it('returns a withheld review to the same details page without touching settings recovery', async () => {
    const { check, router, refresh } = setup('ready', false);
    const detail = routes.find(({ path }) => path === 'ref-tests/:id');
    const guards = detail!.children!.find(({ path }) => path === 'questions')!.canActivate!;
    const result = check(guards[1] as CanActivateFn);
    await vi.waitFor(() => expect(refresh).toHaveBeenCalledTimes(1));
    TestBed.tick();
    expect(router.serializeUrl(await result as UrlTree)).toBe('/ref-tests/item/details');
    expect(routes.find(({ path }) => path === 'settings')!.canActivate).toHaveLength(2);
  });
});
