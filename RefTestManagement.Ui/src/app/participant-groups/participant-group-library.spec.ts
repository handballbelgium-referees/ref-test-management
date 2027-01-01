import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import { Auth } from '../auth/services/auth';
import { GroupError, GroupPage, GroupReceipt, ParticipantGroupData } from './participant-group-data';
import { ParticipantGroupLibrary } from './participant-group-library';

const group = { id: 'group', name: 'Spring', count: 1, version: '9007199254740993' };
const page = { items: [group], hasMore: false };
const member = { id: 'member', version: '1', firstName: 'Test', lastName: 'Fixture', email: 'test@example.invalid',
  confirmedAtUtc: '2098-01-01T00:00:00Z', expiresAtUtc: '2099-01-01T00:00:00Z' };
const receipt = { id: group.id, version: '9007199254740994' };
const source = { groupId: group.id, expectedVersion: group.version };
const target = { ...source, memberId: member.id, expectedMemberVersion: member.version };

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>(done => resolve = done);
  return { promise, resolve };
}

async function setup() {
  const locked = signal(false);
  const lifetime = new AbortController();
  const retire = new Set<() => void>();
  const session = {
    locked, lifetime: lifetime.signal, notice: signal<string | null>(null),
    onRetire(listener: () => void) {
      retire.add(listener);
      return () => retire.delete(listener);
    },
    end() {
      locked.set(true);
      lifetime.abort();
      for (const listener of retire) listener();
    },
  };
  const write = () => vi.fn<() => Promise<GroupReceipt | null>>().mockResolvedValue(receipt);
  const data = {
    canUse: () => !locked(),
    accessKey: signal<object | null>({}), saving: signal(false), close: vi.fn(),
    list: vi.fn<ParticipantGroupData['list']>().mockResolvedValue(page),
    members: vi.fn<ParticipantGroupData['members']>().mockImplementation(async (_, current) =>
      ({ items: current.count === 0 ? [] : [member], hasMore: false })),
    create: write(), rename: write(), retire: write(), add: write(), correct: write(), remove: write(), renew: write(),
  };
  TestBed.configureTestingModule({
    imports: [ParticipantGroupLibrary], providers: [provideTranslateService(), provideRouter([]),
      { provide: Auth, useValue: { session } }],
  }).overrideComponent(ParticipantGroupLibrary, { set: { providers: [{ provide: ParticipantGroupData, useValue: data }] } });
  const fixture = TestBed.createComponent(ParticipantGroupLibrary);
  const element = fixture.nativeElement as HTMLElement;
  const button = (action: string) => element.querySelector<HTMLButtonElement>('[data-action="' + action + '"]')!;
  const field = (name: string) => element.querySelector<HTMLInputElement>('#group-' + name)!;
  async function settle() {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    // A write receipt can mount a new panel, whose page is a separate asynchronous read.
    await fixture.whenStable();
    fixture.detectChanges();
  }
  async function click(action: string) {
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(button(action)?.disabled).toBe(false);
    });
    button(action).click();
    await settle();
  }
  function change(name: string, value: string) {
    const input = field(name);
    input.value = value;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }
  function check(name: string) {
    field(name).click();
    fixture.detectChanges();
  }
  async function escape() {
    const event = new Event('cancel', { cancelable: true });
    element.querySelector('dialog')!.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
    await settle();
  }
  await settle();
  return { data, session, lifetime, fixture, element, button, field, click, change, check, escape, settle };
}

describe('ParticipantGroupLibrary', () => {
  it('keeps the same unsent contact and explicit consent locked until verification', async () => {
    const { data, session, fixture, button, field, click, change, check, settle } = await setup();
    await click('open');
    await click('correct');
    change('firstName', 'Unsent');
    check('storage');
    session.locked.set(true);
    await settle();
    expect(button('confirm').disabled).toBe(true);
    await fixture.componentInstance['confirm']();
    session.locked.set(false);
    await settle();
    expect(field('firstName').value).toBe('Unsent');
    expect(field('storage').checked).toBe(true);
    expect(data.correct).not.toHaveBeenCalled();
    expect(data.members).toHaveBeenCalledOnce();
    await click('confirm');
    expect(data.correct).toHaveBeenCalledOnce();
    expect(data.correct).toHaveBeenCalledWith(expect.objectContaining({ ...target, firstName: 'Unsent' }));
  });

  it.each(['notSent', 'uncertain', 'retired'])('does not apply an interrupted contact receipt after %s', async notice => {
    const { data, session, lifetime, fixture, element, button, field, click, change, check, settle } = await setup();
    await click('open');
    await click('correct');
    change('firstName', 'Unsent');
    check('storage');
    const pending = deferred<GroupReceipt>();
    data.correct.mockReturnValueOnce(pending.promise);
    button('confirm').click();
    if (notice === 'retired') {
      session.end();
      expect(fixture.componentInstance['edit']()).toBeNull();
      expect(fixture.componentInstance['group']()).toBeNull();
    } else {
      session.notice.set(notice);
      lifetime.abort();
    }
    pending.resolve(receipt);
    await settle();
    expect(data.correct).toHaveBeenCalledOnce();
    expect(data.members).toHaveBeenCalledOnce();
    expect(data.list).toHaveBeenCalledOnce();
    expect(element.textContent).not.toContain('participantGroups.success');
    if (notice === 'notSent') {
      expect(field('firstName').value).toBe('Unsent');
      expect(button('confirm').disabled).toBe(false);
    } else {
      expect(element.querySelector('dialog')).toBeNull();
      expect(element.textContent).not.toContain(member.email);
      if (notice === 'uncertain') {
        await click('reload');
        expect(data.list).toHaveBeenCalledTimes(2);
      }
    }
  });

  it('creates a group without contact reads and then opens the saved revision for editing', async () => {
    const { data, button, click, change, escape } = await setup();
    expect(data.list).toHaveBeenCalledWith('MAINTENANCE', '', 0, 20);
    expect(data.members).not.toHaveBeenCalled();
    button('create').focus();
    await click('create');
    expect(button('confirm').disabled).toBe(true);
    await escape();
    expect(document.activeElement).toBe(button('create'));
    expect(data.create).not.toHaveBeenCalled();
    await click('create');
    change('name', '  New team  ');
    await click('confirm');
    expect(data.create).toHaveBeenCalledWith({ name: 'New team' });
    expect(data.members).toHaveBeenCalledWith('MAINTENANCE', { ...receipt, name: 'New team', count: 0 }, 0, 20);
    await click('rename');
    change('name', 'Renamed');
    await click('confirm');
    expect(data.rename).toHaveBeenCalledWith({ groupId: group.id, expectedVersion: receipt.version, name: 'Renamed' });
  });

  it('requires explicit authority and an additional distinct-person decision after a conflict', async () => {
    const { data, element, click, button, field, change, check } = await setup();
    await click('open');
    await click('add');
    change('firstName', member.firstName);
    change('lastName', member.lastName);
    change('email', member.email);
    expect(field('storage').checked).toBe(false);
    expect(button('confirm').disabled).toBe(true);
    element.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    expect(data.add).not.toHaveBeenCalled();
    check('storage');
    data.add.mockRejectedValueOnce(new GroupError('GROUP_CONFIRM_DISTINCT'));
    await click('confirm');
    expect(data.add).toHaveBeenCalledWith({ ...source, firstName: member.firstName, lastName: member.lastName,
      email: member.email, storageAuthorized: true, confirmDistinct: false });
    expect(field('distinct').checked).toBe(false);
    expect(button('confirm').disabled).toBe(true);
    check('distinct');
    expect(button('confirm').disabled).toBe(false);
    await click('confirm');
    expect(data.add).toHaveBeenLastCalledWith(expect.objectContaining({ confirmDistinct: true }));
    expect(data.members).toHaveBeenLastCalledWith('MAINTENANCE', { ...group, version: receipt.version, count: 2 }, 0, 20);
  });

  it('binds correction to both original revisions and never accepts a previous attestation', async () => {
    const { data, click, check, field, change, button } = await setup();
    await click('open');
    await click('correct');
    expect(field('email').value).toBe(member.email);
    check('storage');
    expect(button('confirm').disabled).toBe(true);
    change('firstName', 'Corrected');
    expect(field('storage').checked).toBe(false);
    check('storage');
    await click('confirm');
    expect(data.correct).toHaveBeenCalledWith({ ...target, firstName: 'Corrected', lastName: member.lastName,
      email: member.email, storageAuthorized: true, confirmDistinct: false });
    await click('renew');
    expect(field('storage').checked).toBe(false);
    expect(data.renew).not.toHaveBeenCalled();
    check('storage');
    await click('confirm');
    expect(data.renew).toHaveBeenCalledWith({ ...target, expectedVersion: receipt.version, storageAuthorized: true });
  });

  it.each(['remove', 'retire'] as const)('requires confirmation of %s and scopes it to this group', async action => {
    const { data, element, click, escape } = await setup();
    await click('open');
    await click(action);
    const dialog = element.querySelector('dialog')!;
    expect(dialog.textContent).toContain(group.name);
    expect(dialog.textContent).toContain('participantGroups.' + action + 'Help');
    expect(dialog.querySelector('input')).toBeNull();
    await escape();
    expect(data[action]).not.toHaveBeenCalled();
    await click(action);
    await click('confirm');
    expect(data[action]).toHaveBeenCalledOnce();
    expect(data[action]).toHaveBeenCalledWith(action === 'remove' ? target : source);
    if (action === 'retire') expect(element.querySelector('app-participant-group-members')).toBeNull();
  });

  it.each(['GROUP_STALE', 'GROUP_OUTCOME_UNKNOWN'] as const)(
    'discards the draft and allows no new edit until the library has reloaded after %s', async code => {
      const { data, element, button, click, settle } = await setup();
      await click('open');
      await click('remove');
      const refresh = deferred<GroupPage>();
      data.list.mockReturnValueOnce(refresh.promise);
      data.remove.mockRejectedValueOnce(new GroupError(code));
      await click('confirm');
      expect(data.list).toHaveBeenCalledTimes(2);
      expect(element.querySelector('dialog')).toBeNull();
      expect(element.textContent).not.toContain(member.email);
      expect(element.textContent).toContain('participantGroups.errors.' + code);
      expect(button('create').disabled).toBe(true);
      refresh.resolve(page);
      await settle();
      expect(button('create').disabled).toBe(false);
      expect(data.remove).toHaveBeenCalledOnce();
    },
  );

  it('ignores a late receipt, blocks duplicate writes and closes immediately on permission loss', async () => {
    const { data, element, button, click, escape, settle } = await setup();
    await click('open');
    await click('remove');
    const pending = deferred<GroupReceipt>();
    data.remove.mockReturnValueOnce(pending.promise);
    button('confirm').click();
    button('confirm').click();
    await escape();
    expect(data.remove).toHaveBeenCalledOnce();
    expect(button('cancel').disabled).toBe(true);
    data.accessKey.set(null);
    await settle();
    expect(element.querySelector('dialog')).toBeNull();
    expect(element.textContent).not.toContain(member.email);
    pending.resolve(receipt);
    await settle();
    expect(data.members).toHaveBeenCalledOnce();
    expect(element.textContent).not.toContain('participantGroups.success');
  });

  it('keeps live denial sticky when a cached capability returns, until an explicit retry', async () => {
    const { data, click, element, settle } = await setup();
    data.members.mockRejectedValueOnce(new GroupError('GROUP_FORBIDDEN'));
    await click('open');
    data.accessKey.set(null);
    await settle();
    data.accessKey.set({});
    await settle();
    expect(data.list).toHaveBeenCalledOnce();
    expect(data.members).toHaveBeenCalledOnce();
    expect(element.querySelector('app-participant-group-list')).toBeNull();
    await click('reload');
    expect(data.list).toHaveBeenCalledTimes(2);
    expect(data.members).toHaveBeenCalledOnce();
  });

  it('clears private editor values on a switch to another authorized account', async () => {
    const { data, click, element, settle } = await setup();
    await click('open');
    await click('correct');
    data.accessKey.set({});
    await settle();
    expect(element.querySelector('dialog')).toBeNull();
    expect(element.textContent).not.toContain(member.email);
    expect(element.textContent).not.toContain(group.name);
    expect(data.list).toHaveBeenCalledOnce();
  });
});
