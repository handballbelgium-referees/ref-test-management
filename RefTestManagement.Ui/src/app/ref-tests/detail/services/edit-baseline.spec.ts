import { expect, it } from 'vitest';
import { reconcile } from './edit-baseline';

it('adopts untouched values, keeps local work, accepts agreement and blocks divergent edits', () => {
  expect(reconcile(1, 1, 2)).toEqual({ value: 2, conflict: false });
  expect(reconcile(1, 2, 1)).toEqual({ value: 2, conflict: false });
  expect(reconcile(1, 2, 2)).toEqual({ value: 2, conflict: false });
  expect(reconcile(1, 2, 3)).toEqual({ value: 2, conflict: true });
});
