import { HttpClient } from '@angular/common/http';
import { ApplicationRef, Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { of, throwError } from 'rxjs';
import { describe, expect, it } from 'vitest';
import { Auth } from '../services/auth';
import { RecoveryDestination } from '../services/recovery-destination';
import { authGuard } from './auth-guard';
import { permissionGuard } from './permission-guard';

@Component({template: 'Page'})
class Page {}

describe('protected route recovery', () => {
  it.each([true, false])('runs the permission guard on retry (granted %s)', async granted => {
    let calls = 0;
    TestBed.configureTestingModule({providers: [
      provideRouter([
        { path: '', component: Page },
        { path: 'ref-tests', component: Page, canActivate: [authGuard, permissionGuard('ref-tests:view-list')] },
      ]),
      { provide: HttpClient, useValue: { get: (url: string) => {
        if (url.endsWith('IsAuthenticated')) return ++calls === 1 ? throwError(() => ({ status: 503 })) : of(true);
        return of({ user: { name: 'Fixture', sub: 'one' }, permissions: granted ? ['ref-tests:*'] : [] });
      } } },
    ]});
    await RouterTestingHarness.create('/ref-tests?filter=discard');
    const recovery = TestBed.inject(RecoveryDestination);
    const router = TestBed.inject(Router);
    expect(router.url).toBe('/');
    expect(recovery.destination()?.toString()).toBe('/ref-tests');
    TestBed.inject(Auth).retryAuthenticationCheck();
    recovery.resume();
    await TestBed.inject(ApplicationRef).whenStable();
    expect(router.url).toBe(granted ? '/ref-tests' : '/');
    expect(recovery.destination()).toBeNull();
    expect(recovery.accessDenied()).toBe(!granted);
    expect(calls).toBe(2);
  });
});
