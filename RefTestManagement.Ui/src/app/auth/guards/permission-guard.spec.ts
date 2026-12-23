import { TestBed } from '@angular/core/testing';
import { signal } from '@angular/core';
import { ActivatedRouteSnapshot, provideRouter, Router, RouterStateSnapshot, UrlTree } from '@angular/router';
import { firstValueFrom, Observable } from 'rxjs';
import { afterEach, describe, expect, it } from 'vitest';
import { PermissionsService } from '../services/permissions';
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

  function runGuard(): Observable<boolean | UrlTree> {
    return TestBed.runInInjectionContext(
      () =>
        permissionGuard('ref-tests:read')(
          {} as ActivatedRouteSnapshot,
          { url: '/ref-tests' } as RouterStateSnapshot,
        ) as Observable<boolean | UrlTree>,
    );
  }

  function serialize(result: boolean | UrlTree): string {
    return TestBed.inject(Router).serializeUrl(result as UrlTree);
  }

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
