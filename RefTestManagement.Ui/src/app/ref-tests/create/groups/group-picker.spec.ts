import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import {
  GroupError, type GroupItem, type GroupMember, type GroupMemberPage, ParticipantGroupData,
} from '../../../participant-groups/participant-group-data';
import { GroupPicker } from './group-picker';
import { proposeRoster, type GroupRosterDraft, type GroupRosterSelection } from './group-roster-adapter';

describe('GroupPicker', () => {
  const group: GroupItem = { id: 'group', name: 'Test group', version: '4', count: 51 };
  const draft: GroupRosterDraft = {
    capacity: 200, bindings: new Map(),
    rows: [{ key: 'manual', position: 1, firstName: 'Manual', lastName: 'Fixture', email: 'manual@example.invalid' }],
  };

  function member(position: number): GroupMember {
    return {
      id: 'm' + position, version: '3', firstName: 'Test ' + position, lastName: 'Fixture',
      email: position + '@example.invalid', confirmedAtUtc: '2098-01-01T00:00:00Z', expiresAtUtc: '2099-01-01T00:00:00Z',
    };
  }
  const retained = proposeRoster(draft, new Map([[group.id, {
    group, picks: [{ position: 51, member: member(51) }],
  }]]));

  function page(count: number, offset = 0, limit = 20): GroupMemberPage {
    return {
      items: Array.from({ length: Math.min(count - offset, limit) }, (_, i) => member(offset + i + 1)),
      hasMore: offset + limit < count,
    };
  }

  async function render(snapshot = draft, reviewOnly = false) {
    const data = {
      accessKey: signal<object | null>({}), saving: signal(false), close: vi.fn(),
      list: vi.fn<ParticipantGroupData['list']>().mockResolvedValue({ items: [group], hasMore: false }),
      members: vi.fn<ParticipantGroupData['members']>().mockImplementation(
        async (_, current, offset, limit) => page(current.count!, offset, limit)),
    };
    TestBed.configureTestingModule({ imports: [GroupPicker], providers: [provideTranslateService()] });
    TestBed.overrideComponent(GroupPicker, { set: { providers: [{ provide: ParticipantGroupData, useValue: data }] } });
    const fixture = TestBed.createComponent(GroupPicker);
    const valid = vi.fn(() => true);
    fixture.componentRef.setInput('purpose', 'SESSION');
    fixture.componentRef.setInput('draft', snapshot);
    fixture.componentRef.setInput('reviewOnly', reviewOnly);
    fixture.componentRef.setInput('isCurrent', valid);
    const apply = vi.fn<(value: GroupRosterSelection) => void>(), cancel = vi.fn(), denied = vi.fn(), stale = vi.fn();
    fixture.componentInstance.apply.subscribe(apply);
    fixture.componentInstance.cancel.subscribe(cancel);
    fixture.componentInstance.denied.subscribe(denied);
    fixture.componentInstance.stale.subscribe(stale);
    const host = fixture.nativeElement as HTMLElement;
    const button = (action: string, index = 0) =>
      host.querySelectorAll<HTMLButtonElement>('[data-action="' + action + '"]')[index];
    async function settle() {
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    }
    async function click(action: string, index = 0) {
      button(action, index).click();
      await settle();
      // The mocked directory returns independent promises per page. Angular may become
      // stable between them, before the final page or a later refusal has been processed.
      if (action === 'whole') {
        await vi.waitFor(() => {
          fixture.detectChanges();
          expect(button('whole')?.disabled).toBe(false);
        });
      }
    }
    await settle();
    return { fixture, host, button, data, valid, apply, cancel, denied, stale, click, settle };
  }

  it('loads the whole group with bounded calls and checks all retained pages before applying', async () => {
    const { data, click, button, apply, host, settle } = await render();
    expect(data.members).not.toHaveBeenCalled();
    expect(button('review').disabled).toBe(true);
    await click('open');
    await click('whole');
    expect(data.members.mock.calls.map(args => args.slice(2))).toEqual([[0, 20], [0, 50], [50, 50]]);
    expect(button('clear').textContent).toContain('51/51');
    await click('close');
    await click('review');
    expect(host.querySelector('app-roster-preview')).toBeTruthy();
    expect(apply).not.toHaveBeenCalled();
    await click('apply');
    await vi.waitFor(() => expect(apply).toHaveBeenCalledOnce());
    await settle();
    expect(data.members.mock.calls.slice(-2)).toEqual([
      ['SESSION', group, 0, 50], ['SESSION', group, 50, 50],
    ]);
    const selection = apply.mock.calls[0][0];
    expect(selection.rows).toHaveLength(52);
    expect(selection.rows[0].key).toBe('manual');
    expect(selection.bindings.get(selection.rows[51].key)?.position).toBe(51);
    expect(host.textContent).not.toContain(group.name);
  });

  it('keeps individual selections over page changes and sends exam-only edits with their original binding', async () => {
    const { click, host, button, apply, settle } = await render();
    await click('open');
    await click('next');
    await click('pick', 1);
    await click('previous');
    await click('pick', 0);
    expect(button('clear').textContent).toContain('2/51');
    await click('review');
    const edit = host.querySelector<HTMLInputElement>('input[id$="-firstName-1"]')!;
    edit.value = 'Corrected';
    edit.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    await click('apply');
    const selection = apply.mock.calls[0][0];
    expect(selection.rows.map(row => row.position)).toEqual([1, 1, 22]);
    expect(selection.rows[1].firstName).toBe('Corrected');
    expect(selection.bindings.get(selection.rows[1].key)?.memberId).toBe('m1');
  });

  it('refuses excessive whole-group proposals before loading more rows and permits a subset', async () => {
    const { data, button, click, host } = await render();
    data.list.mockResolvedValue({ items: [{ ...group, count: 1001 }], hasMore: false });
    await click('search');
    await click('open');
    await click('whole');
    expect(data.members).toHaveBeenCalledTimes(1);
    expect(host.querySelector('[role=alert]')?.textContent).toContain('groupPicker.limit');
    expect(button('review').disabled).toBe(true);
    await click('pick');
    expect(button('review').disabled).toBe(false);
    await click('clear');
    expect(button('review').disabled).toBe(true);
  });

  it('keeps the previous selection intact on a failed later page and cancels without modifying the draft', async () => {
    const { data, click, button, apply, cancel, host } = await render();
    await click('open');
    await click('pick');
    data.members.mockResolvedValueOnce(page(group.count, 0, 50)).mockRejectedValueOnce(new Error('private data'));
    await click('whole');
    expect(button('clear').textContent).toContain('1/51');
    expect(host.textContent).not.toContain('private data');
    expect(host.querySelector('[role=alert]')?.textContent).toContain('groupPicker.unavailable');
    await click('cancel');
    expect(apply).not.toHaveBeenCalled();
    expect(cancel).toHaveBeenCalledOnce();
    expect(draft.rows).toHaveLength(1);
    expect(draft.bindings.size).toBe(0);
  });

  it('opens existing bindings for review without a directory read and reports a changed revision by key', async () => {
    const { data, click, stale, apply } = await render(retained, true);
    expect(data.list).not.toHaveBeenCalled();
    data.members.mockRejectedValueOnce(new GroupError('GROUP_STALE'));
    await click('apply');
    expect(data.members).toHaveBeenCalledWith('SESSION', group, 50, 50);
    expect(stale).toHaveBeenCalledWith([retained.rows[1].key]);
    expect(apply).not.toHaveBeenCalled();
  });

  it('expires a pending selection without cancelling a new directory read', async () => {
    const { click, data, button, fixture, settle } = await render();
    await click('open');
    let finish!: (value: { items: GroupItem[]; hasMore: boolean }) => void;
    data.list.mockReturnValueOnce(new Promise(resolve => finish = resolve));
    vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout'] });
    try {
      vi.setSystemTime(new Date(Date.parse(member(1).expiresAtUtc) - 1000));
      button('pick').click();
      fixture.detectChanges();
      button('close').click();
      fixture.detectChanges();
      data.close.mockClear();
      expect(button('clear')).toBeTruthy();
      vi.advanceTimersByTime(1000);
      fixture.detectChanges();
      expect(button('clear')).toBeUndefined();
      expect(button('review').disabled).toBe(true);
      expect(data.close).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
    finish({ items: [group], hasMore: false });
    await settle();
    expect(button('open')).toBeTruthy();
  });

  it('allows explicit removal of a prior entry and never applies a changed source silently', async () => {
    const { click, data, apply, host } = await render(retained, true);
    await click('directory');
    await click('open');
    await click('pick');
    await click('review');
    await click('skip', 1);
    data.members.mockResolvedValueOnce({ items: [{ ...member(1), version: '9' }], hasMore: true });
    await click('apply');
    expect(apply).not.toHaveBeenCalled();
    expect(host.textContent).not.toContain(member(1).email);
  });

  it('rechecks the creator guard after each await and does not issue another page on invalidation', async () => {
    const { data, valid, click, apply, cancel } = await render();
    await click('open');
    await click('whole');
    await click('review');
    data.members.mockClear().mockImplementationOnce(async () => {
      valid.mockReturnValue(false);
      return page(group.count, 0, 50);
    });
    await click('apply');
    expect(data.members).toHaveBeenCalledTimes(1);
    expect(apply).not.toHaveBeenCalled();
    expect(cancel).toHaveBeenCalledOnce();
  });

  it.each([true, false])('checks remaining import access before the next render (authorized %s)', async authorized => {
    const { data, button, apply, cancel, denied } = await render(retained, true);
    data.accessKey.set(authorized ? {} : null);
    button('apply').click();
    expect(data.members).not.toHaveBeenCalled();
    expect(apply).not.toHaveBeenCalled();
    expect(cancel).toHaveBeenCalledTimes(authorized ? 1 : 0);
    expect(denied).toHaveBeenCalledTimes(authorized ? 0 : 1);
  });

  it.each(['role', 'revocation', 'draft', 'destination', 'cancel'] as const)('discards late results after a change to %s', async mode => {
    const { data, click, fixture, apply, cancel, denied, settle, host } = await render(retained, true);
    let resolve!: (value: GroupMemberPage) => void;
    data.members.mockReturnValueOnce(new Promise<GroupMemberPage>(done => resolve = done));
    await click('apply');
    if (mode === 'role') data.accessKey.set({});
    if (mode === 'revocation') data.accessKey.set(null);
    if (mode === 'draft') fixture.componentRef.setInput('draft', { ...retained });
    if (mode === 'destination') fixture.componentRef.setInput('purpose', 'STANDALONE');
    if (mode === 'cancel') host.querySelector('dialog')!.dispatchEvent(new Event('cancel', { cancelable: true }));
    await settle();
    resolve(page(group.count, 50, 50));
    await settle();
    expect(apply).not.toHaveBeenCalled();
    expect(denied).toHaveBeenCalledTimes(mode === 'revocation' ? 1 : 0);
    expect(cancel).toHaveBeenCalledTimes(mode === 'revocation' ? 0 : 1);
    expect(host.querySelector('app-roster-preview')).toBeNull();
    expect(data.close).toHaveBeenCalled();
  });
});
