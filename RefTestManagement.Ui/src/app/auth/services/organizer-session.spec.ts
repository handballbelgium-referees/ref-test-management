import { TestBed } from '@angular/core/testing';
import { ApolloClient, ApolloLink, InMemoryCache } from '@apollo/client';
import { parse } from 'graphql';
import { NEVER, Subject } from 'rxjs';
import { afterEach, expect, it, vi } from 'vitest';
import { PendingDetailEdits } from '../../ref-tests/detail/services/pending-detail-edits';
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

it('stops reads, writes and streams but resumes only the stream once for the verified owner', () => {
  const session = TestBed.inject(OrganizerSession);
  const cache = new InMemoryCache();
  const incoming = [new Subject<ApolloLink.Result>(), new Subject<ApolloLink.Result>(),
    new Subject<ApolloLink.Result>(), new Subject<ApolloLink.Result>()];
  let sends = 0;
  const link = ApolloLink.from([session.link(cache), new ApolloLink(() => incoming[sends++])]);
  const client = new ApolloClient({ link, cache });
  const result = vi.fn();
  const start = (query: string) => ApolloLink.execute(link, { query: parse(query) }, { client }).subscribe(result);
  session.update('first');
  start('query GetRefTests { ok }');
  start('mutation SendRefTestResults { ok }');
  start('subscription RefTestsUpdated { ok }');
  session.pause();
  session.pause();
  start('mutation SendRefTestResults { ok }');
  expect(sends).toBe(3);
  expect(incoming.every(source => !source.observed)).toBe(true);
  session.update('first');
  session.update('first');
  expect(sends).toBe(4);
  incoming[2].next({ data: { ok: false } });
  expect(result).not.toHaveBeenCalled();
  incoming[3].next({ data: { ok: true } });
  expect(result).toHaveBeenCalledTimes(1);
  session.pause();
  session.update('second');
  expect(sends).toBe(4);
  expect(incoming[3].observed).toBe(false);
});

it.each(['same owner', 'other owner', 'lost access', 'signed out'])(
  'T90-07 recovers write protection only for the verified eligible owner after %s', scenario => {
    const session = TestBed.inject(OrganizerSession);
    const edits = TestBed.inject(PendingDetailEdits);
    const grants = ['ref-tests:view-detail', 'ref-tests:update-configuration'];
    session.update('first', grants);
    edits.run('one', '1', () => NEVER, 'updateRefTestConfiguration', {});
    session.update(undefined, [], true);
    session.update(undefined, [], true);
    expect(edits.current('one')?.phase).toBe('unknown');
    if (scenario === 'signed out') session.update();
    session.update(scenario === 'other owner' ? 'second' : 'first',
      scenario === 'lost access' ? ['ref-tests:view-detail'] : grants);
    if (scenario === 'same owner') {
      expect(edits.current('one')).toEqual({ phase: 'unknown', revision: '1' });
      expect(edits.run('two', '1', () => NEVER, 'updateRefTestConfiguration', {})).toBeDefined();
    } else {
      expect(edits.current('one')).toBeUndefined();
    }
  },
);
