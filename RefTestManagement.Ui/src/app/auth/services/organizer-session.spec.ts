import { TestBed } from '@angular/core/testing';
import { ApolloClient, ApolloLink, InMemoryCache } from '@apollo/client';
import { parse } from 'graphql';
import { Subject } from 'rxjs';
import { afterEach, expect, it, vi } from 'vitest';
import { Banner } from '../../services/banner';
import { grantsAccess, OrganizerSession } from './organizer-session';

afterEach(() => TestBed.resetTestingModule());

it.each(['GetRefTests', 'GetAuditLogs', 'RefTestsUpdated', 'SendRefTestResults'])(
  'disposes %s before an old response can populate the new session', name => {
    const session = TestBed.inject(OrganizerSession);
    const cache = new InMemoryCache();
    cache.writeQuery({ query: parse('query { refTests { id } }'),
      data: { refTests: [{ __typename: 'RefTest', id: 'one' }] } });
    cache.writeQuery({ query: parse('query { enabledLanguages }'), data: { enabledLanguages: ['en'] } });
    const incoming = new Subject<ApolloLink.Result>();
    const link = ApolloLink.from([session.link(cache), new ApolloLink(() => incoming)]);
    const client = new ApolloClient({ link, cache });
    const received = vi.fn();
    const banner = TestBed.inject(Banner);
    banner.warning('fixture');
    session.update('first', ['ref-tests:*']);
    const kind = name === 'RefTestsUpdated' ? 'subscription' : name.startsWith('Send') ? 'mutation' : 'query';
    ApolloLink.execute(link, { query: parse(kind + ' ' + name + ' { ok }') }, { client }).subscribe(received);
    expect(incoming.observed).toBe(true);
    session.update('first', ['ref-tests:*']);
    expect(incoming.observed).toBe(true);
    session.update('second', ['ref-tests:*']);
    incoming.next({ data: { ok: true } });
    expect(incoming.observed).toBe(false);
    expect(received).not.toHaveBeenCalled();
    expect(banner.banners()).toEqual([]);
    expect(cache.extract()['RefTest:one']).toBeUndefined();
    expect(cache.extract()['ROOT_QUERY']).not.toHaveProperty('refTests');
    expect(cache.extract()['ROOT_QUERY']).toHaveProperty('enabledLanguages');
  });

it.each(['RefTestTimeExtended', 'RefTestSessionLock', 'ConfirmPersonalDataExport',
  'ConfirmPrivacyWithdrawal'])('keeps %s alive across a logout', name => {
  const session = TestBed.inject(OrganizerSession);
  const incoming = new Subject<ApolloLink.Result>();
  const cache = new InMemoryCache();
  const link = ApolloLink.from([session.link(cache), new ApolloLink(() => incoming)]);
  const client = new ApolloClient({ link, cache });
  session.update('organizer', ['superadmin']);
  const kind = name.startsWith('Confirm') ? 'mutation' : 'subscription';
  const sub = ApolloLink.execute(link, { query: parse(kind + ' ' + name + ' { ok }') },
    { client }).subscribe();
  session.update();
  expect(incoming.observed).toBe(true);
  sub.unsubscribe();
});

it('matches only the appropriate wildcard or superadmin', () => {
  expect(grantsAccess(['ref-tests:*'], 'audit-logs:view')).toBe(false);
  expect(grantsAccess(['ref-tests:*'], 'ref-tests:view-detail-questions')).toBe(true);
  expect(grantsAccess(['superadmin'], 'audit-logs:view')).toBe(true);
});
