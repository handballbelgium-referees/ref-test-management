import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { TestBed } from '@angular/core/testing';
import { Subject, of, throwError } from 'rxjs';
import { afterEach, expect, it, vi } from 'vitest';
import type { EditData } from './edit-outcome';
import { PendingDetailEdits } from './pending-detail-edits';

afterEach(() => TestBed.resetTestingModule());

function confirmation(id: string, editRevision: string) {
  return { data: { updateRefTestConfiguration: { refTest: { id, editRevision }, errors: null } } };
}

it('claims synchronously across editors and releases only on the matching post-outcome read', () => {
  const edits = TestBed.inject(PendingDetailEdits);
  const held = new Subject<{ data: EditData }>();
  const request = vi.fn((id: string) => id === 'one' ? held : of(confirmation(id, '2')));
  const save = (id: string) => edits.run(id, '1', () => request(id), 'updateRefTestConfiguration', {});
  const changed = vi.fn();
  edits.settled.subscribe(changed);
  save('one');
  const stale = edits.current('one');
  expect(save('one')).toBeUndefined();
  save('two');
  expect(request).toHaveBeenCalledTimes(2);
  held.next(confirmation('one', '2'));
  held.complete();
  expect(changed).toHaveBeenCalledTimes(2);
  edits.reconcile('one', stale, '2');
  expect(save('one')).toBeUndefined();
  const outcome = edits.current('one');
  edits.reconcile('one', outcome, '2');
  expect(edits.current('one')).toBeUndefined();
  expect(edits.current('two')?.phase).toBe('refreshing');
  edits.run('one', '2', () => of(confirmation('one', '3')), 'updateRefTestConfiguration', {});
  edits.reconcile('one', outcome, '3');
  expect(edits.current('one')).toBeDefined();
});

it('does not replay unknown saves or release them on a read of the original revision', () => {
  const edits = TestBed.inject(PendingDetailEdits);
  const request = vi.fn(() => throwError(() => new TypeError()));
  edits.run('one', '1', request, 'updateRefTestConfiguration', {});
  const outcome = edits.current('one');
  expect(outcome?.phase).toBe('unknown');
  edits.reconcile('one', outcome, '1');
  expect(edits.run('one', '1', request, 'updateRefTestConfiguration', {})).toBeUndefined();
  expect(request).toHaveBeenCalledOnce();
  edits.reconcile('one', outcome, '2');
  expect(edits.current('one')).toBeUndefined();
});

it('disposes late results with the organizer and starts a fresh session without old holds', () => {
  const edits = TestBed.inject(PendingDetailEdits);
  const held = new Subject<{ data: EditData }>();
  const onSuccess = vi.fn();
  edits.run('one', '1', () => held, 'updateRefTestConfiguration', { onSuccess });
  TestBed.resetTestingModule();
  held.next(confirmation('one', '2'));
  expect(onSuccess).not.toHaveBeenCalled();
  expect(TestBed.inject(PendingDetailEdits).current('one')).toBeUndefined();
});

it('releases a validation rejection only on a fresh matching read and never replays', () => {
  const edits = TestBed.inject(PendingDetailEdits);
  const held = new Subject<{ data: EditData }>();
  const request = vi.fn(() => held);
  edits.run('one', '1', request, 'updateRefTestConfiguration', {});
  const before = edits.current('one');
  held.error(new CombinedGraphQLErrors({
    errors: [{ message: 'Rejected', extensions: { code: 'INVALID_QUESTION_SELECTION' } }],
    data: { updateRefTestConfiguration: null },
  }));
  const outcome = edits.current('one');
  expect(outcome?.phase).toBe('refreshing');
  edits.reconcile('one', before, '1');
  edits.reconcile('one', outcome, '');
  expect(edits.current('one')).toBe(outcome);
  edits.reconcile('one', outcome, '1');
  expect(edits.current('one')).toBeUndefined();
  expect(request).toHaveBeenCalledOnce();
});

it('keeps the same record guarded for the other editor after a contradictory result', () => {
  const edits = TestBed.inject(PendingDetailEdits);
  const request = vi.fn(() => of({
    ...confirmation('one', '2'),
    error: new CombinedGraphQLErrors({ errors: [
      { message: 'Rejected', extensions: { code: 'INVALID_QUESTION_SELECTION' } },
    ] }),
  }));
  edits.run('one', '1', request, 'updateRefTestConfiguration', {});
  const outcome = edits.current('one');
  expect(outcome?.phase).toBe('unknown');
  edits.reconcile('one', outcome, '1');
  expect(edits.run('one', '1', request, 'updateRefTestNotificationSettings', {})).toBeUndefined();
  expect(request).toHaveBeenCalledOnce();
});

it.each(['confirmation', 'error', 'cancellation'])(
  'T90-03 invalidates the old claim on an interrupted %s', outcome => {
    const edits = TestBed.inject(PendingDetailEdits);
    const held = new Subject<{ data: EditData }>();
    const onSuccess = vi.fn();
    const onError = vi.fn();
    const onComplete = vi.fn();
    const request = vi.fn(() => held);
    edits.run('one', '1', request, 'updateRefTestConfiguration', { onSuccess, onError, onComplete });
    const running = edits.current('one');
    edits.suspend();
    const interrupted = edits.current('one');
    expect(interrupted).toEqual({ phase: 'unknown', revision: '1' });
    expect(edits.run('two', '1', request, 'updateRefTestConfiguration', {})).toBeUndefined();
    edits.reconcile('one', interrupted, '2');
    expect(edits.current('one')).toBe(interrupted);
    edits.resume();

    if (outcome === 'confirmation') held.next(confirmation('one', '2'));
    if (outcome === 'error') held.error(new Error('Fixture delivery failure'));
    else held.complete();

    expect(onSuccess).not.toHaveBeenCalled();
    expect(onError).not.toHaveBeenCalled();
    expect(onComplete).not.toHaveBeenCalled();
    edits.reconcile('one', running, '2');
    edits.reconcile('one', interrupted, '1');
    expect(edits.current('one')).toBe(interrupted);
    expect(edits.run('one', '1', request, 'updateRefTestNotificationSettings', {})).toBeUndefined();
    expect(request).toHaveBeenCalledOnce();
    edits.reconcile('one', interrupted, '2');
    expect(edits.current('one')).toBeUndefined();
  },
);
