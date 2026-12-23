import { TestBed } from '@angular/core/testing';
import { ApolloLink } from '@apollo/client';
import { Apollo } from 'apollo-angular';
import { afterEach, expect, it, vi } from 'vitest';
import { completeParticipant, RetiredRecords } from './ref-test-cache-updater';

afterEach(() => TestBed.resetTestingModule());

it('T75-02 accepts nullable delivery but refuses absent evidence and a different participant', () => {
  const snapshot = {
    __typename: 'RefTest', id: 'one', firstName: 'First', lastName: 'Record',
    name: 'First Record', email: 'test@example.invalid', invitationSent: false,
    isAnonymized: false, editRevision: '1', status: 'PENDING', delivery: null,
  } as Parameters<typeof completeParticipant>[0];
  expect(completeParticipant(snapshot, 'one')).toBe(true);
  expect(completeParticipant(snapshot, 'two')).toBe(false);
  for (const editRevision of ['', ' ', '\t']) {
    expect(completeParticipant({ ...snapshot, editRevision }, 'one')).toBe(false);
  }
  for (const key of ['status', 'isAnonymized', 'editRevision', 'id', 'invitationSent',
    'firstName', 'lastName', 'name', 'email']) {
    for (const value of [null, undefined]) {
      expect(completeParticipant({ ...snapshot, [key]: value }, 'one')).toBe(false);
    }
  }
});

it('T83-05 requires every masking field and prevents reappearance after confirmation', () => {
  const cache = { evict: vi.fn(), identify: () => 'RefTest:one' };
  const client = { cache, link: ApolloLink.empty(), setLink: vi.fn() };
  TestBed.configureTestingModule({ providers: [{ provide: Apollo, useValue: { client } }] });
  const retirement = TestBed.inject(RetiredRecords);
  const masked = { id: 'one', isAnonymized: true, firstName: '***', lastName: '***',
    name: '*** ***', email: '***', rejectionReason: null };
  for (const key of Object.keys(masked)) {
    retirement.observe({ ...masked, [key]: undefined });
    expect(retirement.has('one')).toBe(false);
  }
  expect(cache.evict).not.toHaveBeenCalled();
  retirement.observe(masked);
  expect(retirement.has('one')).toBe(true);
  expect(retirement.visible({ id: 'one', isAnonymized: false })).toBe(false);
  expect(retirement.visible({ id: 'two', isAnonymized: false })).toBe(true);
  expect(cache.evict).toHaveBeenCalledWith({ id: 'RefTest:one', broadcast: false });
});
