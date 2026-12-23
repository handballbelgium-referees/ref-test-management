import type { EditData } from '../../ref-tests/detail/services/edit-outcome';
import { PendingDetailEdits } from '../../ref-tests/detail/services/pending-detail-edits';
import { HttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of, Subject } from 'rxjs';
import { afterEach, expect, it, vi } from 'vitest';
import { Auth } from './auth';
import { OrganizerOperations } from './organizer-operations';
import { OrganizerSession } from './organizer-session';

afterEach(() => {
  TestBed.resetTestingModule();
  vi.restoreAllMocks();
});

function mount(hidden = false) {
  const visibility = vi.spyOn(document, 'hidden', 'get').mockReturnValue(false);
  const first = { user: { sub: 'first', name: 'First' }, permissions: ['ref-tests:*'] };
  const responses: Subject<typeof first>[] = [];
  const get = vi.fn((url: string) => {
    if (url.endsWith('IsAuthenticated')) return of(true);
    const pending = new Subject<typeof first>();
    responses.push(pending);
    return pending;
  });
  TestBed.configureTestingModule({
    providers: [provideRouter([]), { provide: HttpClient, useValue: { get } }],
  });
  const auth = TestBed.inject(Auth);
  responses[0].next(first);
  responses[0].complete();
  // A protected route can only mount after the initial visible check succeeded.
  visibility.mockReturnValue(hidden);
  const fixture = TestBed.createComponent(OrganizerOperations);
  fixture.detectChanges();
  const host = fixture.nativeElement as HTMLElement;
  function setHidden(value: boolean) {
    visibility.mockReturnValue(value);
    document.dispatchEvent(new Event('visibilitychange'));
  }
  return { fixture, host, auth, responses, first, setHidden };
}

function pageshow() {
  window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }));
}

it('does not reveal on an ordinary session update or after permanent closure', () => {
  const { host, fixture, responses } = mount();
  const session = TestBed.inject(OrganizerSession);
  window.dispatchEvent(new Event('pagehide'));
  session.update('first', ['ref-tests:*']);
  expect(host.hidden && host.inert).toBe(true);
  pageshow();
  responses[1].next({ user: { name: 'Other', sub: 'second' }, permissions: ['ref-tests:*'] });
  expect(host.hidden && host.inert).toBe(true);
  session.update('first', ['ref-tests:*']);
  fixture.detectChanges();
  expect(host.querySelector('router-outlet')).toBeNull();
});

it('keeps an initially hidden view inert until a fresh visible check succeeds', () => {
  const { host, auth, responses, setHidden, first } = mount(true);
  pageshow();
  auth.refreshPermissions();
  expect(host.hidden && host.inert).toBe(true);
  expect(responses).toHaveLength(1);
  setHidden(false);
  pageshow();
  auth.refreshPermissions();
  expect(responses).toHaveLength(2);
  expect(host.hidden && host.inert).toBe(true);
  responses[1].next(first);
  expect(host.hidden || host.inert).toBe(false);
  pageshow();
  expect(responses).toHaveLength(2);
});

it('coalesces paired events and re-suspends during a pending restore', () => {
  const { host, responses, setHidden, first } = mount();
  setHidden(true);
  window.dispatchEvent(new Event('pagehide'));
  pageshow();
  expect(responses).toHaveLength(1);
  setHidden(false);
  setHidden(false);
  expect(responses).toHaveLength(2);
  window.dispatchEvent(new Event('pagehide'));
  pageshow();
  setHidden(false);
  expect(responses).toHaveLength(3);
  expect(responses[1].observed).toBe(false);
  responses[1].next(first);
  expect(host.hidden && host.inert).toBe(true);
  responses[2].next(first);
  expect(host.hidden || host.inert).toBe(false);
});

it('keeps verification alive after teardown without revealing the old host', () => {
  const { auth, host, fixture, responses, first, setHidden } = mount();
  setHidden(true);
  setHidden(false);
  fixture.destroy();
  expect(auth.user()).toBeNull();
  expect(responses[1].observed).toBe(true);
  responses[1].next(first);
  responses[1].complete();
  expect(auth.user()?.sub).toBe('first');
  expect(host.hidden && host.inert).toBe(true);
  auth.refreshPermissions();
  expect(responses).toHaveLength(3);
});

it('starts verification before re-entry even if the hidden route was destroyed', () => {
  const { fixture, auth, responses, setHidden, first } = mount();
  setHidden(true);
  fixture.destroy();
  expect(auth.isAuthenticated()).toBeUndefined();
  setHidden(false);
  expect(responses).toHaveLength(2);
  setHidden(true);
  expect(responses[1].observed).toBe(false);
  setHidden(false);
  responses[2].next(first);
  expect(auth.isAuthenticated()).toBe(true);
});

it('retains unresolved writes when leaving the shell but clears them on a changed session', () => {
  const { fixture } = mount();
  const edits = fixture.debugElement.injector.get(PendingDetailEdits);
  const request = new Subject<{ data: EditData }>();
  const onSuccess = vi.fn();
  edits.run('one', '1', () => request, 'updateRefTestConfiguration', { onSuccess });
  fixture.destroy();
  const replacement = TestBed.createComponent(OrganizerOperations);
  expect(replacement.debugElement.injector.get(PendingDetailEdits).current('one')?.phase).toBe('saving');
  TestBed.inject(OrganizerSession).update('next', ['ref-tests:*']);
  expect(edits.current('one')).toBeUndefined();
  request.next({ data: { updateRefTestConfiguration: { refTest: { id: 'one', editRevision: '2' }, errors: null } } });
  request.complete();
  expect(onSuccess).not.toHaveBeenCalled();
});
