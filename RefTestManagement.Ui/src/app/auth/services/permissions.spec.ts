import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Permissions } from '../models/permissions';
import { Auth } from './auth';
import { PermissionsService } from './permissions';

describe('PermissionsService', () => {
  const marker = 'A'.repeat(64);
  let http: HttpTestingController;
  let auth: Auth;
  let service: PermissionsService;

  beforeEach(() => {
    vi.useFakeTimers();
    vi.stubGlobal('BroadcastChannel', undefined);
    vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible');
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    service = TestBed.inject(PermissionsService);
    auth = TestBed.inject(Auth);
  });

  afterEach(() => {
    http.verify();
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  async function loadProfile(sub = 'a') {
    http.expectOne('/Account/Session').flush({ version: 1, marker });
    await vi.advanceTimersByTimeAsync(0);
    http.expectOne('/Account/User').flush({ sub, name: 'A', email: null, picture: null });
    return http.expectOne('/Account/Permissions');
  }

  async function loadGrants(grants: string[], sub = 'a') {
    (await loadProfile(sub)).flush(grants);
    await vi.advanceTimersByTimeAsync(0);
  }

  it.each([
    { grants: ['privacy:review-mailbox'], allowed: true },
    { grants: ['superadmin', 'privacy:review-mailbox'], allowed: true },
    { grants: ['superadmin'], allowed: false },
    { grants: ['privacy:*'], allowed: false },
    { grants: ['PRIVACY:REVIEW-MAILBOX'], allowed: false },
    { grants: ['settings:*'], allowed: false },
  ])('requires the exact mailbox review grant for $grants', async ({ grants, allowed }) => {
    await loadGrants(grants);
    expect(service.hasPermission(Permissions.Privacy.ReviewMailbox)).toBe(allowed);
    expect(service.hasPermission(Permissions.Privacy.ReviewMailbox.toUpperCase())).toBe(allowed);
  });

  it('honors a live mailbox denial immediately and through an unchanged grant refresh', async () => {
    const review = Permissions.Privacy.ReviewMailbox;
    const grants = [review, Permissions.Superadmin, 'privacy:*'];
    await loadGrants(grants);
    expect(service.hasPermission(review)).toBe(true);

    service.denyMailboxReview();
    expect(service.hasPermission(review)).toBe(false);
    expect(service.permissions()).toEqual([Permissions.Superadmin, 'privacy:*']);
    await loadGrants([...grants]);
    expect(auth.session.locked()).toBe(false);
    expect(service.hasPermission(review)).toBe(false);
    expect(service.hasPermission(Permissions.Settings.Edit)).toBe(true);
  });

  it('restores a denied mailbox grant only after verified absence and explicit regrant', async () => {
    const review = Permissions.Privacy.ReviewMailbox;
    await loadGrants([review]);
    service.denyMailboxReview();
    await loadGrants([Permissions.Settings.View, review]);
    expect(service.hasPermission(review)).toBe(false);
    expect(service.hasPermission(Permissions.Settings.View)).toBe(true);

    service.refresh();
    await loadGrants([Permissions.Superadmin]);
    expect(service.hasPermission(review)).toBe(false);
    service.refresh();
    await loadGrants([Permissions.Superadmin, review]);
    expect(service.hasPermission(review)).toBe(true);
  });

  it('updates only revoked permissions on the shared minute check without clearing mounted grants', async () => {
    const initial = ['settings:view', 'settings:edit'];
    await loadGrants(initial);
    await vi.advanceTimersByTimeAsync(60_000);
    const pending = await loadProfile();
    expect(auth.session.locked()).toBe(true);
    expect(service.permissions()).toEqual(initial);
    pending.flush(['settings:view']);
    await vi.advanceTimersByTimeAsync(0);

    expect(auth.session.locked()).toBe(false);
    expect(service.hasPermission(Permissions.Settings.View)).toBe(true);
    expect(service.hasPermission(Permissions.Settings.Edit)).toBe(false);
    service.refresh();
    await loadGrants(initial);
    expect(service.hasPermission(Permissions.Settings.Edit)).toBe(true);
  });

  it('keeps the mounted snapshot locked until a failed refresh can be verified', async () => {
    await loadGrants(['settings:view']);
    service.refresh();
    (await loadProfile()).flush(null, { status: 503, statusText: 'Unavailable' });
    await vi.advanceTimersByTimeAsync(0);
    expect(auth.session.phase()).toBe('unavailable');
    expect(auth.session.locked()).toBe(true);
    expect(auth.authenticationState()).toEqual({ status: 'authenticated' });
    expect(auth.isAuthenticated()).toBe(true);
    expect(service.permissions()).toEqual(['settings:view']);

    const retry = auth.session.verify();
    await loadGrants([]);
    expect(await retry).toBe(true);
    expect(auth.session.locked()).toBe(false);
    expect(service.permissions()).toEqual([]);
  });

  it('cannot keep equal grants for a different subject even with the same comparison value', async () => {
    await loadGrants(['superadmin']);
    service.refresh();
    await loadGrants(['superadmin'], 'b');

    expect(auth.session.phase()).toBe('retired');
    expect(auth.isAuthenticated()).toBe(false);
    expect(service.permissions()).toEqual([]);
    expect(service.hasPermission(Permissions.Settings.Edit)).toBe(false);
    service.refresh();
    http.expectNone('/Account/Session');
  });

  it('drops all grants on a bound request conflict and cannot restore them by refreshing', async () => {
    await loadGrants(['superadmin']);
    service.refresh();
    (await loadProfile()).flush(null, { status: 409, statusText: 'Conflict' });
    await vi.advanceTimersByTimeAsync(0);
    expect(auth.session.phase()).toBe('retired');
    expect(auth.user()).toBeNull();
    expect(service.permissions()).toEqual([]);
    service.refresh();
    await vi.advanceTimersByTimeAsync(60_000);
    http.expectNone('/Account/Session');
  });

  it.each([
    { grant: 'settings:view', view: true, edit: false },
    { grant: 'settings:edit', view: false, edit: true },
    { grant: 'settings:*', view: true, edit: true },
    { grant: 'superadmin', view: true, edit: true },
    { grant: 'audit-logs:*', view: false, edit: false },
  ])('resolves settings access for $grant', async ({ grant, view, edit }) => {
    await loadGrants([grant]);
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
    await loadGrants([grant]);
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
    await loadGrants([grant]);
    expect(service.hasPermission(Permissions.ParticipantGroups.View)).toBe(view);
    expect(service.hasPermission(Permissions.ParticipantGroups.Edit)).toBe(edit);
  });
});
