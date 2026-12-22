import { describe, expect, it } from 'vitest';
import { remainingSelection } from './ref-test-operation-manager';

describe('mail selection after queue acknowledgment', () => {
  it('retains rejected targets for a targeted retry', () => {
    const original = new Set(['a', 'b', 'c']);
    expect([...remainingSelection(original, new Set(['a', 'b']))]).toEqual(['c']);
    expect(remainingSelection(original, new Set())).toEqual(original);
    expect(remainingSelection(original, original).size).toBe(0);
  });
});
