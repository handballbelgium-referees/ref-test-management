import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import { GroupError, type GroupItem, type GroupPage, ParticipantGroupData } from './participant-group-data';
import { ParticipantGroupList } from './participant-group-list';

describe('ParticipantGroupList', () => {
  const group: GroupItem = { id: 'group', name: 'Test group', version: '4', count: 28 };
  const page = { items: [group], hasMore: false };

  function render(purpose: 'MAINTENANCE' | 'STANDALONE' | 'SESSION' = 'MAINTENANCE') {
    const data = {
      accessKey: signal<object | null>({}), saving: signal(false),
      list: vi.fn<ParticipantGroupData['list']>().mockResolvedValue(page), members: vi.fn(),
    };
    TestBed.configureTestingModule({
      imports: [ParticipantGroupList],
      providers: [provideTranslateService(), { provide: ParticipantGroupData, useValue: data }],
    });
    const fixture = TestBed.createComponent(ParticipantGroupList);
    fixture.componentRef.setInput('purpose', purpose);
    const opened = vi.fn(), create = vi.fn(), loaded = vi.fn(), error = vi.fn();
    fixture.componentInstance.opened.subscribe(opened);
    fixture.componentInstance.create.subscribe(create);
    fixture.componentInstance.loaded.subscribe(loaded);
    fixture.componentInstance.error.subscribe(error);
    const host = fixture.nativeElement as HTMLElement;
    const search = () => host.querySelector<HTMLInputElement>('input[type=search]')!;
    const button = (action: string) => host.querySelector<HTMLButtonElement>('[data-action="' + action + '"]')!;
    async function settle() {
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    }
    return { fixture, host, button, search, data, opened, create, loaded, error, settle };
  }

  it('lists only metadata and requires a successful read before opening or creating a group', async () => {
    const { fixture, button, data, opened, create, loaded, settle } = render();
    fixture.detectChanges();
    expect(button('create').disabled).toBe(true);
    await settle();
    expect(loaded).toHaveBeenCalledOnce();
    expect(data.list).toHaveBeenCalledWith('MAINTENANCE', '', 0, 20);
    expect(button('open').textContent).toContain(group.name);
    button('open').click();
    button('create').click();
    expect(opened).toHaveBeenCalledWith(group);
    expect(create).toHaveBeenCalledOnce();
    expect(data.members).not.toHaveBeenCalled();
    fixture.componentRef.setInput('busy', true);
    await settle();
    expect(button('open').disabled).toBe(true);
    expect(button('create').disabled).toBe(true);
  });

  it.each(['SESSION', 'STANDALONE'] as const)('has no maintenance controls for %s', async purpose => {
    const { button, data, settle } = render(purpose);
    await settle();
    expect(data.list).toHaveBeenCalledWith(purpose, '', 0, 20);
    expect(button('create')).toBeNull();
    expect(button('open')).toBeTruthy();
    expect(data.members).not.toHaveBeenCalled();
  });

  it('uses the submitted search term across pages and starts new searches on the first page', async () => {
    const { data, search, button, settle, host } = render();
    await settle();
    data.list.mockResolvedValueOnce({ ...page, hasMore: true });
    const term = search();
    term.value = '  Test  ';
    term.dispatchEvent(new Event('input'));
    const enter = new KeyboardEvent('keydown', { key: 'Enter', cancelable: true });
    term.dispatchEvent(enter);
    expect(enter.defaultPrevented).toBe(true);
    await settle();
    expect(data.list).toHaveBeenLastCalledWith('MAINTENANCE', 'Test', 0, 20);
    term.value = 'other';
    term.dispatchEvent(new Event('input'));
    button('next').click();
    await settle();
    expect(document.activeElement).toBe(host.querySelector('section'));
    expect(data.list).toHaveBeenLastCalledWith('MAINTENANCE', 'Test', 20, 20);
    expect(button('next').disabled).toBe(true);
    data.list.mockResolvedValueOnce({ items: [], hasMore: false });
    button('search').click();
    await settle();
    expect(data.list).toHaveBeenLastCalledWith('MAINTENANCE', 'other', 0, 20);
    expect(host.textContent).toContain('groupPanels.noMatch');
  });

  it('won’t repaint a superseded request or preserve the search after access disappears', async () => {
    let finish!: (value: GroupPage) => void;
    const { fixture, host, search, data, loaded, settle } = render();
    data.list.mockReturnValueOnce(new Promise<GroupPage>(resolve => finish = resolve));
    await settle();
    search().value = 'Test';
    search().dispatchEvent(new Event('input'));
    data.list.mockResolvedValueOnce({ items: [], hasMore: false });
    fixture.componentRef.setInput('refresh', 1);
    await settle();
    finish(page);
    await settle();
    expect(loaded).toHaveBeenCalledOnce();
    expect(host.textContent).not.toContain(group.name);
    data.accessKey.set(null);
    await settle();
    expect(search()).toBeNull();
    data.accessKey.set({});
    await settle();
    expect(search().value).toBe('');
    expect(data.list).toHaveBeenLastCalledWith('MAINTENANCE', '', 0, 20);
  });

  it('shows a private read failure in the shared banner and requires a manual retry', async () => {
    const { data, loaded, host, button, settle } = render();
    data.list.mockRejectedValueOnce(new Error('private data'));
    await settle();
    expect(host.querySelector('app-banner [role=alert]')?.textContent).toContain('groupPanels.unavailable');
    expect(host.textContent).not.toContain('private data');
    expect(button('create').disabled).toBe(true);
    expect(loaded).not.toHaveBeenCalled();
    expect(data.list).toHaveBeenCalledTimes(1);
    button('retry').click();
    await settle();
    expect(loaded).toHaveBeenCalledOnce();
    expect(button('create').disabled).toBe(false);
  });

  it('returns a safe access error to the owner without offering a retry', async () => {
    const { data, error, button, settle } = render();
    data.list.mockRejectedValueOnce(new GroupError('GROUP_FORBIDDEN'));
    await settle();
    expect(error).toHaveBeenCalledWith('GROUP_FORBIDDEN');
    expect(button('retry')).toBeNull();
    expect(button('create').disabled).toBe(true);
  });
});
