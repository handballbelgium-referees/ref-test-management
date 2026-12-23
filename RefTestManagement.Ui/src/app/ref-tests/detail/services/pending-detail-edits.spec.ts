import { TestBed } from '@angular/core/testing';
import { Subject, of, throwError } from 'rxjs';
import { afterEach, expect, it, vi } from 'vitest';
import { PendingDetailEdits } from './pending-detail-edits';

afterEach(() => TestBed.resetTestingModule());

it('claims synchronously across editors and releases only on the matching post-outcome read', () => {
  const edits = TestBed.inject(PendingDetailEdits);
  const held = new Subject<{ data: { ok: boolean } }>();
  const request = vi.fn(() => held);
  const save = (id: string) => edits.run(id, '1', request, () => true, {});
  const changed = vi.fn();
  edits.settled.subscribe(changed);
  save('one');
  const stale = edits.current('one');
  expect(save('one')).toBeUndefined();
  save('two');
  expect(request).toHaveBeenCalledTimes(2);
  held.next({ data: { ok: true } });
  held.complete();
  expect(changed).toHaveBeenCalledTimes(2);
  edits.reconcile('one', stale, '2');
  expect(save('one')).toBeUndefined();
  const outcome = edits.current('one');
  edits.reconcile('one', outcome, '2');
  expect(edits.current('one')).toBeUndefined();
  expect(edits.current('two')?.phase).toBe('refreshing');
  edits.run('one', '2', () => of({ data: { ok: true } }), () => true, {});
  edits.reconcile('one', outcome, '3');
  expect(edits.current('one')).toBeDefined();
});

it('does not replay unknown saves or release them on a read of the original revision', () => {
  const edits = TestBed.inject(PendingDetailEdits);
  const request = vi.fn(() => throwError(() => new TypeError()));
  edits.run('one', '1', request, () => true, {});
  const outcome = edits.current('one');
  expect(outcome?.phase).toBe('unknown');
  edits.reconcile('one', outcome, '1');
  expect(edits.run('one', '1', request, () => true, {})).toBeUndefined();
  expect(request).toHaveBeenCalledOnce();
  edits.reconcile('one', outcome, '2');
  expect(edits.current('one')).toBeUndefined();
});

it('disposes late results with the organizer and starts a fresh session without old holds', () => {
  const edits = TestBed.inject(PendingDetailEdits);
  const held = new Subject<{ data: { ok: boolean } }>();
  const onSuccess = vi.fn();
  edits.run('one', '1', () => held, () => true, { onSuccess });
  TestBed.resetTestingModule();
  held.next({ data: { ok: true } });
  expect(onSuccess).not.toHaveBeenCalled();
  expect(TestBed.inject(PendingDetailEdits).current('one')).toBeUndefined();
});
