import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  GroupError, type GroupItem, type GroupMember, type GroupMemberPage, ParticipantGroupData,
} from './participant-group-data';
import { ParticipantGroupMembers } from './participant-group-members';

describe('ParticipantGroupMembers', () => {
  const group: GroupItem = { id: 'group', name: 'Test group', version: '4', count: 1 };
  const member: GroupMember = {
    id: 'member', version: '3', firstName: 'Test', lastName: 'Fixture', email: 'test@example.invalid',
    confirmedAtUtc: '2098-06-17T22:30:00Z', expiresAtUtc: '2099-06-17T22:30:00Z',
  };
  const page = { items: [member], hasMore: false };

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  function render(purpose: 'MAINTENANCE' | 'STANDALONE' | 'SESSION' = 'MAINTENANCE') {
    const data = {
      accessKey: signal<object | null>({}), saving: signal(false),
      members: vi.fn<ParticipantGroupData['members']>().mockResolvedValue(page),
    };
    TestBed.configureTestingModule({
      imports: [ParticipantGroupMembers],
      providers: [provideTranslateService(), { provide: ParticipantGroupData, useValue: data }],
    });
    const fixture = TestBed.createComponent(ParticipantGroupMembers);
    fixture.componentRef.setInput('purpose', purpose);
    fixture.componentRef.setInput('group', group);
    const host = fixture.nativeElement as HTMLElement;
    const button = (action: string) => host.querySelector<HTMLButtonElement>('[data-action="' + action + '"]')!;
    const outputs = {
      close: vi.fn(), add: vi.fn(), rename: vi.fn(), retire: vi.fn(), correct: vi.fn(), remove: vi.fn(),
      renew: vi.fn(), stale: vi.fn(), error: vi.fn(), loaded: vi.fn(), picked: vi.fn(), whole: vi.fn(),
    };
    for (const key of Object.keys(outputs) as (keyof typeof outputs)[]) {
      fixture.componentInstance[key].subscribe(outputs[key]);
    }
    async function settle() {
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    }
    return { fixture, host, button, data, outputs, settle };
  }

  it('uses the group revision and Brussels expiry, with separate actions and no default renewal', async () => {
    const { fixture, host, button, data, outputs, settle } = render();
    fixture.detectChanges();
    expect(button('add').disabled).toBe(true);
    await settle();
    expect(data.members).toHaveBeenCalledWith('MAINTENANCE', group, 0, 20);
    expect(host.querySelector('time')?.textContent).toContain('18/06/2099, 00:30');
    expect(host.querySelector('time')?.getAttribute('datetime')).toBe(member.expiresAtUtc);
    expect(host.querySelectorAll('tbody tr')).toHaveLength(1);
    expect(host.querySelectorAll('[data-action=renew]')).toHaveLength(1);
    expect(host.textContent).toContain(member.email);
    expect(button('whole')).toBeNull();
    expect(button('pick')).toBeNull();
    expect(outputs.renew).not.toHaveBeenCalled();
    for (const action of ['add', 'rename', 'retire', 'close'] as const) {
      button(action).click();
      expect(outputs[action]).toHaveBeenCalledOnce();
    }
    for (const action of ['correct', 'renew', 'remove'] as const) {
      button(action).click();
      expect(outputs[action]).toHaveBeenCalledWith(member);
    }
    fixture.componentRef.setInput('busy', true);
    await settle();
    expect(button('renew').disabled).toBe(true);
    expect(button('close').disabled).toBe(true);
  });

  it.each(['SESSION', 'STANDALONE'] as const)('supports explicit group or row selection across pages for %s', async purpose => {
    const { fixture, button, data, outputs, settle } = render(purpose);
    const expanded = { ...group, count: 21 };
    const last = { ...member, id: 'last' };
    fixture.componentRef.setInput('group', expanded);
    data.members.mockResolvedValueOnce({ ...page, hasMore: true }).mockResolvedValueOnce({ items: [last], hasMore: false });
    await settle();
    for (const action of ['add', 'rename', 'retire', 'correct', 'renew', 'remove']) {
      expect(button(action)).toBeNull();
    }
    expect(outputs.picked).not.toHaveBeenCalled();
    expect(outputs.whole).not.toHaveBeenCalled();
    expect(button('pick').getAttribute('aria-pressed')).toBe('false');
    button('pick').click();
    expect(outputs.picked).toHaveBeenCalledWith({ member, position: 1 });
    fixture.componentRef.setInput('selectedIds', new Set([member.id]));
    await settle();
    expect(button('pick').getAttribute('aria-pressed')).toBe('true');
    button('next').click();
    await settle();
    expect(data.members).toHaveBeenLastCalledWith(purpose, expanded, 20, 20);
    expect(button('pick').getAttribute('aria-pressed')).toBe('false');
    button('pick').click();
    expect(outputs.picked).toHaveBeenLastCalledWith({ member: last, position: 21 });
    button('whole').click();
    expect(outputs.whole).toHaveBeenCalledOnce();
    expect(data.members).toHaveBeenCalledTimes(2);
  });

  it('clears the visible page at expiry while the tab remains open', async () => {
    vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout'] });
    vi.setSystemTime(new Date(Date.parse(member.expiresAtUtc) - 1000));
    const { host, fixture, outputs, button } = render();
    fixture.detectChanges();
    await Promise.resolve();
    fixture.detectChanges();
    expect(button('renew')).toBeTruthy();
    vi.advanceTimersByTime(1000);
    fixture.detectChanges();
    expect(outputs.stale).toHaveBeenCalledOnce();
    expect(host.textContent).not.toContain(member.email);
    expect(button('renew')).toBeNull();
    expect(outputs.renew).not.toHaveBeenCalled();
  });

  it('guards a click after expiry if the timer has not run yet', async () => {
    const { button, outputs, settle } = render('SESSION');
    await settle();
    vi.spyOn(Date, 'now').mockReturnValue(Date.parse(member.expiresAtUtc));
    button('pick').click();
    expect(outputs.stale).toHaveBeenCalledOnce();
    expect(outputs.picked).not.toHaveBeenCalled();
  });

  it('clears the old page while refreshing and ignores late responses after access loss', async () => {
    const { fixture, data, host, outputs, settle } = render();
    await settle();
    let finish!: (value: GroupMemberPage) => void;
    data.members.mockReturnValueOnce(new Promise<GroupMemberPage>(resolve => finish = resolve));
    fixture.componentRef.setInput('group', { ...group, version: '5' });
    await settle();
    expect(host.textContent).not.toContain(member.email);
    data.accessKey.set(null);
    await settle();
    finish(page);
    await settle();
    expect(host.textContent).not.toContain(group.name);
    expect(host.textContent).not.toContain(member.email);
    expect(outputs.loaded).toHaveBeenCalledOnce();
  });

  it('drops stale revisions and routes permission loss to the owner', async () => {
    const { fixture, button, data, outputs, settle } = render();
    data.members.mockRejectedValueOnce(new GroupError('GROUP_STALE'));
    await settle();
    expect(outputs.stale).toHaveBeenCalledOnce();
    expect(button('add').disabled).toBe(true);
    data.members.mockRejectedValueOnce(new GroupError('FEATURE_DISABLED'));
    fixture.componentRef.setInput('refresh', 1);
    await settle();
    expect(outputs.error).toHaveBeenCalledWith('FEATURE_DISABLED');
    expect(button('add').disabled).toBe(true);
    expect(button('retry')).toBeNull();
  });

  it('offers retry for ordinary read failures and a valid add action on an empty group', async () => {
    const { fixture, button, data, host, settle } = render();
    fixture.componentRef.setInput('group', { ...group, count: 0 });
    data.members.mockRejectedValueOnce(new Error('private data')).mockResolvedValueOnce({ items: [], hasMore: false });
    await settle();
    expect(host.querySelector('app-banner [role=alert]')?.textContent).toContain('groupPanels.unavailable');
    expect(host.textContent).not.toContain('private data');
    expect(button('add').disabled).toBe(true);
    button('retry').click();
    await settle();
    expect(host.textContent).toContain('groupPanels.noMembers');
    expect(button('add').disabled).toBe(false);
  });
});
