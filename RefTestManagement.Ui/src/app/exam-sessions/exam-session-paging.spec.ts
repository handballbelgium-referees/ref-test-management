import { ApplicationRef, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import type { SessionDirectory } from './exam-session-data';
import { sessionPaging } from './exam-session-paging';

function batch(id: string, endCursor: string | null, totalCount = 2): SessionDirectory {
  return {
    nodes: [{ id, name: id, title: 'Session', createdAtUtc: '2027-01-03T08:30:00Z', rosterLockedAtUtc: null }],
    totalCount,
    pageInfo: { hasNextPage: !!endCursor, endCursor },
  };
}

function setup() {
  const identity = signal<string | undefined>('first');
  const online = signal(true);
  const read = vi.fn<(user: string, cursor: string | null) => Promise<SessionDirectory>>();
  const paging = TestBed.runInInjectionContext(() => sessionPaging(identity, online, read));
  const app = TestBed.inject(ApplicationRef);
  async function settle() {
    TestBed.tick();
    await app.whenStable();
  }
  return { ...paging, read, online, identity, settle };
}

describe('sessionPaging', () => {
  it('does not publish overlapping batches and stops if the server keeps repeating its cursor', async () => {
    const { read, pages, loadMore, settle } = setup();
    read.mockResolvedValueOnce(batch('first', 'cursor'))
      .mockResolvedValueOnce(batch('first', null))
      .mockResolvedValueOnce(batch('new', 'cursor', 3))
      .mockResolvedValueOnce(batch('other', 'cursor', 3));
    await settle();
    loadMore();
    await settle();
    expect(read).toHaveBeenCalledTimes(4);
    expect(pages.error()?.message).toBe('EXAM_SESSION_CHANGED');
    expect(pages.hasValue()).toBe(false);
  });

  it('revalidates the loaded depth after reconnect, stopping early when the list shrinks', async () => {
    const { read, pages, loadMore, settle, online } = setup();
    read.mockResolvedValueOnce(batch('a', 'cursor'))
      .mockResolvedValueOnce(batch('b', null))
      .mockResolvedValueOnce(batch('c', null, 1));
    await settle();
    loadMore();
    await settle();
    expect(pages.value()?.page.nodes.map(row => row.id)).toEqual(['a', 'b']);
    online.set(false);
    await settle();
    expect(pages.hasValue()).toBe(false);
    online.set(true);
    await settle();
    expect(pages.value()?.page.nodes.map(row => row.id)).toEqual(['c']);
    expect(read.mock.calls.map(([, cursor]) => cursor)).toEqual([null, 'cursor', null]);
  });

  it('discards an append after a principal change and restarts the new view on page one', async () => {
    const { read, pages, loadMore, settle, identity } = setup();
    let finish!: (page: SessionDirectory) => void;
    read.mockResolvedValueOnce(batch('a', 'one'))
      .mockImplementationOnce(() => new Promise(resolve => finish = resolve))
      .mockResolvedValueOnce(batch('other', 'two'));
    await settle();
    loadMore();
    TestBed.tick();
    identity.set('second');
    TestBed.tick();
    finish(batch('b', null));
    await settle();
    expect(pages.value()?.page.nodes.map(row => row.id)).toEqual(['other']);
    expect(read).toHaveBeenLastCalledWith('second', null);
  });
});
