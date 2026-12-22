import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { afterEach, expect, it, vi } from 'vitest';
import { Auth } from './auth';
import { OrganizerOperations } from './organizer-operations';
import { OrganizerSession } from './organizer-session';

afterEach(() => TestBed.resetTestingModule());

it('hides a suspended organizer until revalidated and permanently closes on account change', () => {
  const refreshPermissions = vi.fn();
  TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: Auth, useValue: { refreshPermissions } }] });
  const session = TestBed.inject(OrganizerSession);
  session.update('first', ['ref-tests:*']);
  const fixture = TestBed.createComponent(OrganizerOperations);
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  window.dispatchEvent(new Event('pagehide'));
  expect(el.hidden).toBe(true);
  session.update('first', ['ref-tests:*']);
  expect(el.hidden).toBe(false);
  session.update('second', ['ref-tests:*']);
  expect(el.hidden).toBe(true);
  session.update('first', ['ref-tests:*']);
  fixture.detectChanges();
  expect(el.querySelector('router-outlet')).toBeNull();
});
