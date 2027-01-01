import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { Subject } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import {
  AddParticipantGroupMemberGQL, CorrectParticipantGroupMemberGQL, CreateParticipantGroupGQL,
  GetParticipantGroupMembersGQL, GetParticipantGroupsGQL, RemoveParticipantGroupMemberGQL,
  RenameParticipantGroupGQL, RenewParticipantGroupMemberGQL, RetireParticipantGroupGQL,
} from '../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';
import { GroupError, ParticipantGroupData } from './participant-group-data';

const group = { id: 'group', name: 'Group', version: '9007199254740993', count: 1 };
const source = { groupId: group.id, expectedVersion: group.version };
const contact = { firstName: 'Test', lastName: 'Fixture', email: 'test@example.invalid' };
const member = { ...contact, id: 'member', version: '1',
  confirmedAtUtc: '2098-01-01T00:00:00Z', expiresAtUtc: '2099-01-01T00:00:00Z' };
const target = { ...source, memberId: member.id, expectedMemberVersion: member.version };
const add = { ...source, ...contact, storageAuthorized: true, confirmDistinct: false };
const page = { items: [group], hasMore: false };
const members = { items: [member], hasMore: false };
const options = {
  fetchPolicy: 'no-cache', errorPolicy: 'none',
  context: { queryDeduplication: false, privateSignal: expect.any(AbortSignal) },
};
const grants = [...ExamSessionAccess.create, Permissions.ParticipantGroups.View, Permissions.ParticipantGroups.Edit];

function setup() {
  const permissions = signal<string[]>(grants);
  const status = signal('ready');
  const locked = signal(false);
  let requestsLifetime = new AbortController();
  const retirement = new Set<() => void>();
  const session = {
    locked, fresh: () => !locked(),
    get lifetime() { return requestsLifetime.signal; },
    onRetire(listener: () => void) {
      retirement.add(listener);
      return () => retirement.delete(listener);
    },
    suspend() {
      locked.set(true);
      requestsLifetime.abort();
      requestsLifetime = new AbortController();
    },
    retire() {
      this.suspend();
      for (const listener of retirement) listener();
    },
  };
  const user = signal({ sub: 'staff' });
  const authenticationState = signal({ status: 'authenticated' });
  const disabled = signal<string[]>([]);
  const requests: Subject<unknown>[] = [];
  function operation() {
    return vi.fn((_options: { context: { privateSignal: AbortSignal } }) => {
      const request = new Subject<unknown>();
      requests.push(request);
      return request.asObservable();
    });
  }
  const list = operation(), read = operation(), create = operation(), rename = operation(), retire = operation();
  const addMember = operation(), correct = operation(), remove = operation(), renew = operation();
  TestBed.configureTestingModule({
    providers: [
      ParticipantGroupData,
      { provide: Auth, useValue: { user, authenticationState, session } },
      { provide: PermissionsService, useValue: {
        permissions, hasPermission: (key: string) => permissions().includes(key),
      } },
      { provide: FeatureCapabilities, useValue: { status, has: (key: string) => !disabled().includes(key) } },
      { provide: GetParticipantGroupsGQL, useValue: { fetch: list } },
      { provide: GetParticipantGroupMembersGQL, useValue: { fetch: read } },
      { provide: CreateParticipantGroupGQL, useValue: { mutate: create } },
      { provide: RenameParticipantGroupGQL, useValue: { mutate: rename } },
      { provide: RetireParticipantGroupGQL, useValue: { mutate: retire } },
      { provide: AddParticipantGroupMemberGQL, useValue: { mutate: addMember } },
      { provide: CorrectParticipantGroupMemberGQL, useValue: { mutate: correct } },
      { provide: RemoveParticipantGroupMemberGQL, useValue: { mutate: remove } },
      { provide: RenewParticipantGroupMemberGQL, useValue: { mutate: renew } },
    ],
  });
  const data = TestBed.inject(ParticipantGroupData);
  TestBed.tick();
  return { data, user, session, status, authenticationState, permissions, disabled, requests, list, read,
    create, rename, retire, addMember, correct, remove, renew };
}

describe('ParticipantGroupData', () => {
  it('uses the exact destination, approval and independent maintenance requirements before doing any work', async () => {
    const { data, permissions, disabled, requests, authenticationState } = setup();
    expect(data.canUse('MAINTENANCE')).toBe(true);
    disabled.set(['ManageParticipantGroups']);
    await expect(data.create({ name: 'Group' })).rejects.toEqual(new GroupError('GROUP_FORBIDDEN'));
    expect(data.canUse('SESSION')).toBe(true);
    disabled.set(['ImportParticipantGroups']);
    await expect(data.members('SESSION', group)).rejects.toEqual(new GroupError('GROUP_FORBIDDEN'));
    expect(data.canUse('MAINTENANCE')).toBe(true);
    disabled.set(['CreateSessions']);
    expect(data.canUse('STANDALONE')).toBe(true);
    expect(data.canUse('SESSION')).toBe(false);
    disabled.set(['SubmitForApproval']);
    expect(data.canUse('STANDALONE')).toBe(false);
    permissions.set([...grants, Permissions.RefTests.Approve]);
    expect(data.canUse('STANDALONE')).toBe(true);
    disabled.set([]);
    permissions.set([Permissions.ParticipantGroups.View, Permissions.RefTests.Create]);
    expect(data.canUse('STANDALONE')).toBe(true);
    expect(data.canUse('SESSION')).toBe(false);
    await expect(data.remove(target)).rejects.toEqual(new GroupError('GROUP_FORBIDDEN'));
    permissions.set([Permissions.ParticipantGroups.Edit]);
    expect(data.canUse('MAINTENANCE')).toBe(false);
    permissions.set([Permissions.ParticipantGroups.Edit, Permissions.ParticipantGroups.View]);
    expect(data.canUse('MAINTENANCE')).toBe(true);
    expect(data.canUse('STANDALONE')).toBe(false);
    authenticationState.set({ status: 'checking' });
    await expect(data.list('MAINTENANCE')).rejects.toEqual(new GroupError('GROUP_FORBIDDEN'));
    expect(requests).toHaveLength(0);
  });

  it('loads names before contacts, supersedes earlier searches and rechecks every requested page', async () => {
    const { data, list, read, requests } = setup();
    const stale = data.list('SESSION');
    requests[0].next({ data: { participantGroups: page } });
    const latest = data.list('SESSION', 'New', 50, 50);
    expect(list).toHaveBeenLastCalledWith({
      ...options, variables: { purpose: 'SESSION', search: 'New', offset: 50, limit: 50 },
    });
    expect(read).not.toHaveBeenCalled();
    const first = data.members('SESSION', group);
    requests[1].next({ data: { participantGroups: page } });
    requests[2].next({ data: { participantGroupMembers: members } });
    await expect(stale).resolves.toBeNull();
    await expect(latest).resolves.toEqual(page);
    await expect(first).resolves.toEqual(members);
    const recheck = data.members('SESSION', group);
    expect(read).toHaveBeenCalledTimes(2);
    expect(read).toHaveBeenLastCalledWith({
      ...options, variables: { purpose: 'SESSION', ...source, offset: 0, limit: 20 },
    });
    requests[3].next({ data: { participantGroupMembers: members } });
    await expect(recheck).resolves.toEqual(members);
  });

  it('detects expiration or a changed visible count even before the next revision is recorded', async () => {
    const { data, requests } = setup();
    const last = data.members('STANDALONE', { ...group, count: 22 }, 20);
    requests[0].next({ data: { participantGroupMembers: members } });
    await expect(last).rejects.toEqual(new GroupError('GROUP_STALE'));
    const first = data.members('STANDALONE', { ...group, count: 2 }, 0, 1);
    requests[1].next({ data: { participantGroupMembers: members } });
    await expect(first).rejects.toEqual(new GroupError('GROUP_STALE'));
    for (const expiresAtUtc of ['2000-01-01T00:00:00Z', 'invalid']) {
      const pending = data.members('MAINTENANCE', group);
      requests.at(-1)!.next({ data: { participantGroupMembers: { ...members, items: [{ ...member, expiresAtUtc }] } } });
      await expect(pending).rejects.toEqual(new GroupError('GROUP_STALE'));
    }
  });

  it('aborts in-flight reads on close, identity, capability or grant change, and destruction', async () => {
    const { data, read, requests, user, disabled, permissions } = setup();
    const cancel = [
      () => data.close(),
      () => user.set({ sub: 'another' }),
      () => disabled.set(['ImportParticipantGroups']),
      () => permissions.set([]),
      () => TestBed.resetTestingModule(),
    ];
    for (const [index, stop] of cancel.entries()) {
      if (index === 3) disabled.set([]);
      if (index === 4) permissions.set(grants);
      const pending = data.members('SESSION', group);
      const signal = read.mock.calls[index][0].context.privateSignal;
      expect(requests[index].observed).toBe(true);
      stop();
      if (index < cancel.length - 1) TestBed.tick();
      await expect(pending).resolves.toBeNull();
      expect(requests[index].observed).toBe(false);
      expect(signal.aborted).toBe(true);
    }
  });

  it('permanently closes all purposes and a pending read even for the same subject and grants', async () => {
    const { data, session, requests, user, read } = setup();
    const pending = data.members('SESSION', group);
    session.retire();
    session.locked.set(false);
    user.set({ sub: 'staff' });
    expect(data.accessKey('SESSION')).toBeNull();
    expect(data.accessKey('MAINTENANCE')).toBeNull();
    expect(data.accessKey('STANDALONE')).toBeNull();
    requests[0].next({ data: { participantGroupMembers: members } });
    await expect(pending).resolves.toBeNull();
    expect(read.mock.calls[0][0].context.privateSignal.aborted).toBe(true);
    await expect(data.add(add)).rejects.toEqual(new GroupError('GROUP_FORBIDDEN'));
    expect(requests).toHaveLength(1);
  });

  it('locks drafts through temporary checks but permanently drops only a revoked policy', async () => {
    const { data, session, user, permissions, status, disabled, requests } = setup();
    const manager = data.accessKey('MAINTENANCE');
    const picker = data.accessKey('SESSION');
    session.suspend();
    user.set({ sub: 'staff' });
    status.set('loading');
    disabled.set(['ManageParticipantGroups', 'ImportParticipantGroups']);
    expect(data.accessKey('MAINTENANCE')).toBe(manager);
    expect(data.accessKey('SESSION')).toBe(picker);
    session.locked.set(false);
    status.set('unavailable');
    expect(data.canUse('MAINTENANCE')).toBe(false);
    await expect(data.add(add)).rejects.toEqual(new GroupError('GROUP_UNAVAILABLE'));
    expect(requests).toHaveLength(0);
    permissions.set(grants.filter(grant => grant !== Permissions.ParticipantGroups.Edit));
    expect(data.accessKey('MAINTENANCE')).toBeNull();
    disabled.set([]);
    status.set('ready');
    expect(data.accessKey('SESSION')).toBe(picker);
    permissions.set(grants);
    expect(data.accessKey('MAINTENANCE')).not.toBe(manager);
    expect(data.canUse('MAINTENANCE')).toBe(true);
    disabled.set(['ImportParticipantGroups']);
    expect(data.accessKey('SESSION')).toBeNull();
    disabled.set([]);
    expect(data.accessKey('SESSION')).not.toBe(picker);
  });

  it('never retries a paused selection or write on return to the same session', async () => {
    const { data, requests, session, read, addMember } = setup();
    const selection = data.members('SESSION', group);
    session.suspend();
    await expect(selection).rejects.toEqual(new GroupError('GROUP_UNAVAILABLE'));
    expect(read.mock.calls[0][0].context.privateSignal.aborted).toBe(true);
    session.locked.set(false);
    const pending = data.add(add);
    session.suspend();
    session.locked.set(false);
    requests[1].next({ data: { addParticipantGroupMember: { id: group.id, version: '2', errorCode: null } } });
    await expect(pending).resolves.toBeNull();
    expect(addMember.mock.calls[0][0].context.privateSignal.aborted).toBe(true);
    expect(data.saving()).toBe(false);
    expect(requests).toHaveLength(2);
  });

  it('drops responses when the role changes before the next render and preserves harmless refreshes', async () => {
    const { data, disabled, permissions, requests } = setup();
    const key = data.accessKey('SESSION');
    disabled.set(['ManageParticipantGroups']);
    expect(data.accessKey('SESSION')).toBe(key);
    const pending = data.members('SESSION', group);
    requests[0].next({ data: { participantGroupMembers: members } });
    permissions.set(grants.filter(grant => grant !== Permissions.ParticipantGroups.Edit));
    expect(data.canUse('SESSION')).toBe(true);
    // The draft remains authorized. Its mounted panel needs a Retry action
    // because it cannot accept this reply and the access key will not change.
    expect(data.accessKey('SESSION')).toBe(key);
    await expect(pending).rejects.toEqual(new GroupError('GROUP_UNAVAILABLE'));
  });

  it('submits each maintenance action exactly once and waits for a matching receipt', async () => {
    const { data, requests, create, rename, retire, addMember, correct, remove, renew } = setup();
    const next = { id: group.id, version: '9007199254740994' };
    const actions = [
      [() => data.create({ name: group.name }), create, 'createParticipantGroup', { name: group.name }],
      [() => data.rename({ ...source, name: 'New' }), rename, 'renameParticipantGroup', { ...source, name: 'New' }],
      [() => data.add(add), addMember, 'addParticipantGroupMember', add],
      [() => data.correct({ ...add, ...target }), correct, 'correctParticipantGroupMember', { ...add, ...target }],
      [() => data.remove(target), remove, 'removeParticipantGroupMember', target],
      [() => data.renew({ ...target, storageAuthorized: true }), renew, 'renewParticipantGroupMember',
        { ...target, storageAuthorized: true }],
      [() => data.retire(source), retire, 'retireParticipantGroup', source],
    ] as const;
    for (const [call, mutate, field, input] of actions) {
      const pending = call();
      requests.at(-1)!.next({ loading: true });
      expect(data.saving()).toBe(true);
      await expect(data.retire(source)).resolves.toBeNull();
      await expect(data.list('MAINTENANCE')).resolves.toBeNull();
      expect(mutate).toHaveBeenCalledOnce();
      expect(mutate).toHaveBeenCalledWith({ ...options, variables: { input } });
      requests.at(-1)!.next({ data: { [field]: { ...next, errorCode: null } } });
      await expect(pending).resolves.toEqual(next);
      expect(data.saving()).toBe(false);
    }
    expect(requests).toHaveLength(actions.length);
  });

  it('keeps only allowlisted refusal codes and discards private text and partial data', async () => {
    const { data, requests } = setup();
    const known = data.add(add);
    requests[0].next({ data: { addParticipantGroupMember: { errorCode: 'GROUP_CONFIRM_DISTINCT' } } });
    await expect(known).rejects.toEqual(new GroupError('GROUP_CONFIRM_DISTINCT'));
    const stale = data.members('MAINTENANCE', group);
    requests[1].error(new CombinedGraphQLErrors({
      errors: [{ message: 'PrivateMarker', extensions: { code: 'GROUP_STALE' } }],
    }));
    await expect(stale).rejects.toEqual(new GroupError('GROUP_STALE'));
    const refused = data.list('MAINTENANCE');
    requests[2].error({ statusCode: 403, message: 'PrivateMarker' });
    await expect(refused).rejects.toEqual(new GroupError('GROUP_FORBIDDEN'));
    const incomplete = data.members('MAINTENANCE', group);
    requests[3].next({ error: new Error('PrivateMarker'), data: { participantGroupMembers: members } });
    await expect(incomplete).rejects.toEqual(new GroupError('GROUP_UNAVAILABLE'));
  });

  it.each(['transport', 'empty', 'mismatch', 'malformed', 'GROUP_OUTCOME_UNKNOWN'])(
    'reports an unconfirmed write without retrying or guessing after %s', async reason => {
      const { data, requests, remove } = setup();
      const pending = data.remove(target);
      if (reason === 'transport') requests[0].error(new Error('GROUP_STALE'));
      else if (reason === 'empty') requests[0].complete();
      else requests[0].next({ data: { removeParticipantGroupMember: {
        errorCode: reason === 'mismatch' ? null : reason,
        id: 'other', version: '2',
      } } });
      await expect(pending).rejects.toEqual(new GroupError('GROUP_OUTCOME_UNKNOWN'));
      expect(remove).toHaveBeenCalledOnce();
      expect(data.saving()).toBe(false);
    },
  );
});
